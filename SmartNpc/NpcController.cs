using System;
using System.Diagnostics.CodeAnalysis;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using Dalamud.Game.Gui.NamePlate;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using SmartNpc.Core;

namespace SmartNpc;

/// <summary>
/// NPC 的整体编排：生成 / 每帧驱动 / 销毁。
///
/// 分工（四层，每层只干一件事）：
///   · <see cref="NpcFactory"/>   —— 造人与销毁（游戏接口）
///   · <see cref="NpcAppearance"/>—— 外观写入与换装
///   · <see cref="NpcBehavior"/>  —— 决策：去哪、用什么姿态（产出世界坐标目标）
///   · <see cref="NpcMotion"/>    —— 执行：位移、加减速、转向、动画状态
///   · <see cref="NpcAnimator"/>  —— 表情与动作
///   · <see cref="NpcBrain"/>     —— 人格、台词、说话
///
/// ⚠️ 分层不是为了好看，是因为旧版把决策和执行揉在一起时，
/// 决策刚算出的"想去哪"会被下一帧的跟随公式覆盖掉 —— 自主性一个字也写不进去。
/// </summary>
public sealed unsafe class NpcController : IDisposable
{
    private IPluginLog _log;

    private NpcHandle? _npc;

    // ── 玩家实测速度（v0.13.0）──
    // 移动层的基速由它派生，于是"你走她小走、你跑她小跑"。
    // 只取水平分量：斜坡/跳台上的垂直速度不代表走路快慢。
    private readonly PlayerGaitLatch _playerGait = new();

    private readonly PlayerJumpDetector _playerJump = new();
    private readonly NpcSeparation _npcGroup = new();
    internal NpcSocial Social { get; } = new();
    private NpcFactory.SpawnDrawState? _spawnDraw;
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private double _lastTime;
    private float _delta;

    // ── 站稳窗口（v0.18.17，修「换区后她出现时立刻跟随会平移一段距离」）──
    //
    // 现象：自动重召唤点亮刚结束，如果玩家立刻走动触发跟随，她会以"没有走路
    // 动画"的姿势平移一小段，之后才恢复正常 —— 模型刚重建完的那个短窗口里，
    // 位置在写、走路动画还没接管（点亮期被 return 挡住不动，一点亮就立刻能动）。
    //
    // 修法：点亮结束后压 <see cref="SettleSeconds"/> 秒的"站稳窗口"，
    // 期间强制 <c>_motion.Paused = true</c>（站着、播待机），窗口过后才允许跟随。
    // 手动召唤同样经过点亮流程，一并受益。
    private float _settleTimer;

    /// <summary>点亮结束后的站稳时长（秒）。太短平移残留，太长"召唤了却不动"。</summary>
    private const float SettleSeconds = 1.2f;

    // ── 动画接管控闸（v0.18.21，真正治"站笔直滑行"）──
    //
    // slide-trace 实锤：站稳窗口 1.2s 到期后她开始位移，但**动画要到约 2.2s 才接管**
    // （模型重建期间我们写进 BaseOverride 的值每帧都被游戏冲掉，base 读回来是 0）。
    // 中间这 1 秒多她照常位移、没有走路动画 = 用户看到的"站的笔直的滑动"。
    //
    // 靠猜时间永远对不齐（模型加载快慢随机器/场景变），所以改成**闭环闸门**：
    // 写进去的值真的留住了（NpcAnimator.AnimationConfirmed）才允许位移。
    private float _animWait;

    /// <summary>最多等动画接管多久（秒）。到点放行，避免模型异常时她永远站那儿不动。</summary>
    private const float AnimWaitMaxSeconds = 4f;

    /// <summary>
    /// 平移取证剩余帧数（v0.18.18）。点亮结束后记 5 秒（300 帧）：
    /// 逻辑位置 / 绘制对象位置 / 玩家位置逐帧落盘 slide-trace.txt。
    /// <b>如果逻辑位置不动而绘制对象在滑 → 游戏自己的插值在作怪；
    /// 如果逻辑位置自己在动 → 移动层/瞬移在作怪</b>。两条路修法完全不同，
    /// v0.18.17 的站稳窗口没治好平移，就是因为缺这份分诊数据。
    /// </summary>
    private int _slideTraceFrames;


    /// <summary>
    /// 上一帧到这一帧的秒数。
    ///
    /// ⚠️ 这行曾经是个**恒等于 0 的 bug**，而且一次废掉三个功能：
    /// 动作的自动停止计时、自动闲聊的计时、动画自检的计时，全部因为 <c>delta == 0</c> 而永不推进。
    /// 表现为"动作停不下来""人格完全不生效"。
    /// 修法就一条：**先算 delta，再更新 _lastTime**，顺序不能反。
    /// </summary>
    public float FrameDelta => _delta;
    private NpcAppearance? _appearance;
    private bool _wasTeleported;

    /// <summary>上一次见到她时所在的区域。换区后要清掉行为层的"玩家静止"计时，
    /// 否则她会以为玩家一直没动，换区完立刻凑过来搭话。
    /// ⚠️ <c>NpcHandle.TerritoryId</c> 是 <c>uint</c>，字段类型要跟着用 uint。</summary>
    private uint _lastTerritory;

    /// <summary>对象表验证连续失败的帧数（v0.17.7）。连续 60 帧失败才判死。</summary>
    private int _invalidFrames;

    private GlamourerBridge? _glamourer;
    private NpcMotion? _motion;
    private NpcAnimator? _animator;
    private NpcBrain? _brain;
    // 短期情绪状态独立于 Brain 生命周期，软重召唤和换区重建 Brain 时继续保留。
    private readonly NpcMoodState _mood = new();
    private NpcBehavior? _behaviour;
    private float _slappyProbeTimer;
    private NpcSlappyCompatibility _slappyCompatibility = NpcSlappyCompatibility.Missing("尚未召唤");

    /// <summary>v0.18.55：Penumbra 个人分组桥（召唤挂 / 送走解）。</summary>
    private Core.PenumbraBridge? _penumbra;

    /// <summary>行为层（面板与诊断用它读当前状态）。</summary>
    public NpcBehavior? Behaviour => _behaviour;

    /// <summary>
    /// 她的 <c>Character*</c> 地址（v0.18.37：面板「试听」要用它发声）。
    /// 不在场时为 <see cref="nint.Zero"/>。
    /// </summary>
    public nint NpcAddress => _npc is { IsAlive: true } h ? h.Address : nint.Zero;

    /// <summary>避障层（面板与诊断读它）。</summary>

    /// <summary>移动层（面板与诊断读它）。</summary>
    public NpcMotion? Motion => _motion;

    /// <summary>主 NPC 当前是否满足 SlappyGrabby 的人形宠物控制前置条件。</summary>
    public NpcSlappyCompatibility SlappyCompatibility => _slappyCompatibility;

    private IFramework?        _framework;
    private IObjectTable?      _objectTable;
    private IClientState?      _clientState;
    private IChatGui?          _chat;
    private Dalamud.Plugin.Services.IDataManager? _data;
    private Configuration? _config;
    private IDalamudPluginInterface? _pi;
    private SlappyInput? _slappy;
    internal SlappyInput? Slappy => _slappy;
    private ICondition? _condition;

    /// <summary>自建诊断文件（由 <c>Plugin</c> 注入）。Dalamud 日志到 100MB 就停写，不能依赖它。</summary>
    private DiagFile? _diag;

    /// <summary>诊断落盘通道。⚠️ setter 会同步转发给动画器 —— 姿势管线（PlayEmote 成败、
    /// 兜底切换）的关键行也要落盘，而 Serilog 信息行不进任何本机可读日志（v0.18.64）。</summary>
    public DiagFile? Diag
    {
        get => _diag;
        set
        {
            _diag = value;
            if (_animator is not null)
                _animator.Diag = value;
        }
    }

    /// <summary>帧计数，用于周期性落盘诊断。</summary>
    private int _frames;

    public NpcController(IPluginLog? log = null)
    {
        // ⚠️ 构造期 Dalamud 还没注入 [PluginService]，传进来的 log 完全可能是 null。
        // 这里**不能**直接 _log = log 然后就到处 _log.Information(...)——
        // 那会在"第一条日志"上炸掉，而构造函数抛异常 = 整个插件加载不出来。
        // 真实的 log 会在 Attach() 里补上（那时服务已经注入好了）。
        _log = log ?? NullLog.Instance;
        NpcFactory.DiagnosticLog = message => _log.Information("[SmartNpc] {0}", message);
    }

    /// <summary>
    /// 服务还没注入时的空日志：所有方法都是安全的空操作。
    ///
    /// 为什么不直接让 <c>_log</c> 可空然后到处判空？因为有 30 多处调用点，
    /// 散落的判空迟早会漏一处 —— 漏那一处就是插件加载失败。
    /// 换成一个"什么都不做"的对象，一处判空都不用加。
    ///
    /// ⚠️ <c>IPluginLog</c> 继承自 <c>ILog</c>，所以<b>五个级别</b>
    /// （Error/Warning/Information/Debug/Verbose）外加 <c>Info</c> 别名、
    /// <c>Write</c>、两个属性全都要实现，少一个都编译不过。
    /// 带 <c>Exception</c> 的重载签名是 <c>Exception?</c> + <c>params object[]</c>
    /// （不是 <c>object?[]</c>）—— 写错可空性只是警告，但数组元素类型不匹配会直接报错。
    /// </summary>
    private sealed class NullLog : IPluginLog
    {
        public static readonly NullLog Instance = new();
        private NullLog() { }

        public void Error(string messageTemplate, params object[] values) { }
        public void Error(Exception? exception, string messageTemplate, params object[] values) { }
        public void Fatal(string messageTemplate, params object[] values) { }
        public void Fatal(Exception? exception, string messageTemplate, params object[] values) { }
        public void Warning(string messageTemplate, params object[] values) { }
        public void Warning(Exception? exception, string messageTemplate, params object[] values) { }
        public void Information(string messageTemplate, params object[] values) { }
        public void Information(Exception? exception, string messageTemplate, params object[] values) { }
        public void Debug(string messageTemplate, params object[] values) { }
        public void Debug(Exception? exception, string messageTemplate, params object[] values) { }
        public void Verbose(string messageTemplate, params object[] values) { }
        public void Verbose(Exception? exception, string messageTemplate, params object[] values) { }

        /// <summary>Serilog 的 Info 级别别名，与 <see cref="Information"/> 同一个出口。</summary>
        public void Info(string messageTemplate, params object[] values) { }
        public void Info(Exception? exception, string messageTemplate, params object[] values) { }

        public void Write(Serilog.Events.LogEventLevel level, Exception? exception,
                          string messageTemplate, params object[] values) { }

        public Serilog.ILogger Logger => Serilog.Log.Logger;

        /// <summary>接口要求可读写，所以给个带默认值的自动属性。</summary>
        public Serilog.Events.LogEventLevel MinimumLogLevel { get; set; } = Serilog.Events.LogEventLevel.Verbose;
    }

    /// <summary>绑定 Dalamud 服务并开始每帧驱动。</summary>
    public void Attach(IFramework framework, IObjectTable objectTable, IClientState clientState,
                       IChatGui chat, IDalamudPluginInterface pi, Dalamud.Plugin.Services.IDataManager data,
                       Configuration config, ICondition? condition = null, IPluginLog? log = null)
    {
        // 到这里服务已经注入完毕了：如果构造期拿到的 log 是空的（NullLog），
        // 就在这儿换成真的 —— 否则插件虽然能加载，但全程没有日志可查。
        if (log is not null) _log = log;

        _data   = data;
        _config = config;
        _framework   = framework;
        _objectTable = objectTable;
        _clientState = clientState;
        _chat        = chat;
        _pi          = pi;
        _slappy = new SlappyInput(pi);

        // 战斗 / 生产状态要靠它判断（"该不该凑过来搭话"）。
        // 没给也不致命：行为层会一直当成"平静"，退化成纯跟随。
        _condition = condition;

        // Glamourer 设计读取（只读磁盘，不注册 IPC，不进它的状态系统）。
        // 建失败不致命——只是"外观设计"这个功能用不了。
        try { _glamourer = new GlamourerBridge(pi, data, _log); }
        catch (Exception ex) { _log.Error(ex, "[SmartNpc] Glamourer 桥接初始化失败，外观设计功能不可用。"); }

        // v0.18.55：Penumbra 个人分组（引用官方 Penumbra.Api，只调用不注册）。
        // 建失败不致命——只是"单独 mod 分组"这个功能用不了。
        try { _penumbra = new Core.PenumbraBridge(pi, _log); }
        catch (Exception ex) { _log.Error(ex, "[SmartNpc] Penumbra 桥接初始化失败，分组功能不可用。"); }

        // v0.18.69.22：副 NPC（随从）管理器 —— 所有副槽位，各持一套与主 NPC
        // 同源的运行栈。由本控制器的每帧回调在**所有主 NPC 提前 return 之前**驱动。
        SubNpcs = new SubNpcManager(_log) { Slappy = _slappy };
        SubNpcs.Attach(objectTable, clientState, chat, data, config, condition, _glamourer);
        SubNpcs.ConfigSaveRequested = SaveConfig;
        SubNpcs.OnNameRepaired = OnNpcNameRepaired;   // v0.18.69.28：副 NPC 名字补写后也让 Penumbra 重画

        ApplySettings(config);
        _framework.Update += OnFrameworkUpdate;
    }

    /// <summary>副 NPC（随从）管理器（v0.18.69.22，Attach 后可用）。</summary>
    public SubNpcManager? SubNpcs { get; private set; }

    /// <summary>副 NPC 管理器要落存档时借道这里（SaveConfig 是私有的，包一层）。</summary>
    internal void SaveNow() => SaveConfig();

    internal void ApplyUndo(Configuration config, bool mainDesignChanged)
    {
        QueueSave();
        if (!config.SocialEnabled && Social.Busy) Social.Stop();
        ApplySettings(config);
        if (!mainDesignChanged) return;
        if (config.GlamourerDesignId == Guid.Empty) ApplyAppearanceFromPlayer();
        ApplyConfiguredDesign();
    }

    /// <summary>副 NPC 管理器在服务未注入时用的空日志（NullLog 是私有的，包一层）。</summary>
    internal static IPluginLog NullLogForSub() => NullLog.Instance;

    public bool HasNpc => _npc is { IsAlive: true };

    /// <summary>主 NPC 的短期情绪状态。即使暂时送走也保留本次进程内的状态。</summary>
    public NpcMoodState Mood => _mood;

    /// <summary>把主 NPC 的短期状态恢复到四项基线。</summary>
    public void ResetMood() => _mood.Reset();

    /// <summary>把主 NPC 和所有副 NPC 的短期状态恢复到四项基线。</summary>
    public void ResetAllMoods()
    {
        _mood.Reset();
        SubNpcs?.ResetAllMoods();
    }

    /// <summary>把配置的可选开关与当前战斗状态合并，作为所有目标交互出口的唯一判据。</summary>
    internal bool CombatTargetingBlocked => NpcTargetable.CombatBlocked(_config, _condition);

    private bool IsTargetableByPlayer(bool configured) => configured && !CombatTargetingBlocked;

    internal string StatusText => NpcFeedback.Status(HasNpc, _respawnTimer, _spawnDraw != null, _motion);

    /// <summary>动作/表情模块（供面板读它从 Emote 表载入的真实动作名）。</summary>
    public NpcAnimator? Animator => _animator;

    /// <summary>由 Plugin 接到 <c>SavePluginConfig</c>（配置对象本身不该管持久化）。</summary>
    public Action? ConfigSaveRequested { get; set; }

    internal string? SaveError { get; private set; }
    private float _saveDelay;
    internal bool SavePending => _saveDelay > 0;
    internal bool SettingsChanged { get; private set; }
    // 设置面板用此序号区分本帧的编辑和面板外的改动。自动保存本身不会产生新的撤销步骤。
    internal long SettingsRevision { get; private set; }
    internal void QueueSave()
    {
        SettingsRevision++;
        SettingsChanged = true;
        _saveDelay = 1.5f;
    }

    internal void TickSave(float delta)
    {
        if (_saveDelay > 0 && (_saveDelay -= delta) <= 0) SaveConfig();
    }

    private void SaveConfig()
    {
        SettingsRevision++;
        _saveDelay = 0;
        try
        {
            if (ConfigSaveRequested is null) throw new InvalidOperationException("未连接配置保存接口");
            _config?.Sanitize();
            ConfigSaveRequested();
            SaveError = null;
        }
        catch (Exception ex)
        {
            SaveError = "设置保存失败，请重试。";
            _log.Error(ex, "[SmartNpc] 保存配置失败");
        }
    }

    // ── v0.18.45 显示名同步（目标信息栏/名牌）──
    internal Action? RequestNamePlateRedraw { get; set; }
    private NpcHandle? _plateActor;
    private string _plateName = string.Empty;
    private bool _plateVisible, _platePending;
    private float _plateDelay;

    private void SyncPrimaryName(NpcHandle handle, bool visible, float dt)
    {
        var wanted = NpcNaming.ObjectName(_config?.NpcName);
        var found = NpcNaming.ReadName(handle.Address);
        // 用户输入只要求名牌刷新。仅在同一实例已经同步的名字又被清除或替换时要求外观重绘。
        bool repaired = found != wanted && handle == _plateActor && _plateName == wanted;
        if (found != wanted)
        {
            if (repaired) NpcNaming.TraceRewrite(handle.Address, "补写", wanted, found);
            NpcNaming.WriteName(handle.Address, wanted);
        }
        SyncNamePlate(handle, wanted, visible, repaired, dt);
        if (repaired) OnNpcNameRepaired(handle.ObjectIndex);
    }

    // 仅从已核对过创建表的帧更新。角色不可见时等重绘完成，再请求刷新缓存。
    private void SyncNamePlate(NpcHandle handle, string name, bool visible, bool repaired, float dt)
    {
        _platePending |= repaired || handle != _plateActor || name != _plateName || visible && !_plateVisible;
        _plateActor = handle;
        _plateName = name;
        _plateVisible = visible;
        _plateDelay = MathF.Max(0, _plateDelay - dt);
        if (!visible || !_platePending || _plateDelay > 0 || RequestNamePlateRedraw == null) return;
        _plateDelay = .25f; // 连续输入合并刷新，最后一次修改仍会送达。
        _platePending = false;
        try { RequestNamePlateRedraw(); }
        catch (Exception ex) { _log?.Warning(ex, "[SmartNpc] 名牌刷新失败"); }
    }

    internal void UpdateNamePlate(INamePlateUpdateContext context, IReadOnlyList<INamePlateUpdateHandler> handlers)
    {
        // 本地角色可能共用无效实体 ID。只改地址和索引都匹配的那一块名牌。
        if (!_plateVisible || _npc is not { IsAlive: true } actor || actor != _plateActor) return;
        foreach (var plate in handlers)
        {
            if (plate.GameObject is not { } obj || obj.Address != actor.Address || obj.ObjectIndex != actor.ObjectIndex) continue;
            if (plate.Name.TextValue != _plateName) plate.Name = _plateName;
            break;
        }
    }

    // ── v0.18.69.27 名字重申（主 NPC）──
    //
    // 现场（go-dump 40 块 / 80 秒全覆盖）：名字写进去了，但缓冲的**首字节被清成 00**，
    // 尾巴的 UTF-8 字节还在 —— 等于"有人把字符串设成了空"。于是读名字的地方
    // （头顶名牌 / 目标信息栏 / Penumbra·Glamourer 的对象列表）全都拿到空串。
    // 副 NPC 自 0.18.69.24 就有"点亮补写 + 每 0.5s 核对重写"，所以它们没事；
    // 主 NPC 只在召唤/改名时写一次，一旦被清就永远空着 —— 这就是"主 NPC 独有"的原因。
    // v0.18.69.28：名字核对从"每 0.5s"改成"每帧"（见 OnFrameworkUpdate）——
    // Penumbra 的「角色绑定」是按对象名字匹配 collection 的，名字空着的窗口越短越好。
    // 每帧成本 = 读最多 64 字节 + 字符串比较，不一致才写（被清的频率只有几分钟一次）。

    // ── v0.18.69.28 Penumbra 分组绑定重申 ──
    //
    // 用户反馈「主角色 mod 指定通道很不稳定，经常进游戏后没有绑定，要人工重新指定刷新才生效」。
    // 旧实现只在召唤那一刻调一次 SetCollectionForObject —— 进游戏自动召唤时 Penumbra 可能
    // 还没就绪 / 对象还没被它认出 / 调用落空，之后就再没人补，只能手动重选（带了 Redraw 才生效）。
    // 现在每 1 秒回读 GetCollectionForObject 核对一次，没挂上就补挂，
    // 掉过之后再挂上就补一次 Redraw（模型已经建好，不 redraw 不生效）。
    private const float PenumbraCheckSeconds = 1.0f;
    private float _penumbraCheckTimer;
    private bool  _penumbraAssignedOnce;   // 本对象是否曾成功挂上过
    private bool  _penumbraWarned;         // 补挂失败是否已提示过（每秒重试不刷屏）
    private string _penumbraLastSig = string.Empty;   // 追踪去重（离线/未就绪）
    private string _penumbraLastState = string.Empty; // 追踪去重（1s 回读状态）
    private string _penumbraLastActionSig = string.Empty; // 追踪去重（补挂动作）
    private bool   _penumbraWasBad;        // 上次回读是否不对（恢复后补一次 Redraw）

    // v0.18.69.29：从 Penumbra 自己的「角色绑定」（active_collections.json 的 Individuals）
    // 解析出用户指定给她的 collection —— 用户只在 Penumbra 界面里绑、SmartNpc 面板
    // PenumbraCollectionId 为空时，靠这个知道"该挂哪个分组"。读盘每 10 秒最多一次。
    private Guid     _roleCollection;
    private string   _roleName = string.Empty;
    private DateTime _roleReadTime = DateTime.MinValue;

    /// <summary>读不到就是空列表——面板据此显示"Glamourer 没装/没找到设计"。</summary>
    public IReadOnlyList<(Guid Id, string Name)> GetDesigns()
        => _glamourer is null ? Array.Empty<(Guid, string)>() : _glamourer.GetDesigns();

    public bool GlamourerAvailable => _glamourer is not null && _glamourer.GetDesigns().Count > 0;

    // ── v0.18.55 Penumbra 个人分组 ──

    /// <summary>Penumbra 的分组列表（没装/没开就是空列表，面板显示提示）。</summary>
    public IReadOnlyList<(Guid Id, string Name)> GetPenumbraCollections()
        => _penumbra?.GetCollections() ?? new List<(Guid, string)>();

    [MemberNotNullWhen(true, nameof(_config))]
    private bool HasConfiguration(out string error)
    {
        error = _config is null ? "配置尚未就绪。" : string.Empty;
        return _config is not null;
    }

    /// <summary>面板选中一个分组：记住 + 她在场就立刻挂上（带 redraw）。</summary>
    public bool ApplyPenumbraCollection(Guid id, string name, out string error)
    {
        if (!HasConfiguration(out error)) return false;

        if (_penumbra is null)
        {
            error = "Penumbra 桥接不可用。";
            return false;
        }

        if (!_penumbra.IsPenumbraRunning)
        {
            error = string.IsNullOrEmpty(_penumbra.LastError) ? "Penumbra 没在运行。" : _penumbra.LastError;
            return false;
        }

        _config.PenumbraCollectionId   = id;
        _config.PenumbraCollectionName = name ?? string.Empty;
        SaveConfig();

        if (_npc is { IsAlive: true } handle)
        {
            var (ok, msg) = _penumbra.AssignToObject(handle.ObjectIndex, id);
            if (ok)
            {
                _penumbra.Redraw(handle.ObjectIndex);   // 她已经在场，补 redraw 让 mod 立刻生效
                _penumbraAssignedOnce = true;
                _penumbraCheckTimer   = 0f;             // 下一帧回读核对一次
                _penumbraLastSig      = "ok";
                _penumbraWarned       = false;
            }
            else
            {
                error = msg;
                _chat?.Print($"[SmartNpc] 挂分组失败：{msg}");
            }
            return ok;
        }

        return true;
    }

    /// <summary>面板选「不挂分组」：清配置 + 她在场就解绑。</summary>
    public void ClearPenumbraAssignment(out string error)
    {
        if (!HasConfiguration(out error)) return;

        _config.PenumbraCollectionId   = Guid.Empty;
        _config.PenumbraCollectionName = string.Empty;
        _penumbraAssignedOnce = false;
        _penumbraWarned       = false;
        _penumbraLastSig      = string.Empty;
        SaveConfig();

        if (_npc is { IsAlive: true } handle && _penumbra is not null)
        {
            var (ok, msg) = _penumbra.ClearObject(handle.ObjectIndex);
            if (!ok) error = msg;
        }
    }

    /// <summary>
    /// v0.18.69.29：读 Penumbra 自己的「角色绑定」，得到用户指定给她的 collection。
    ///
    /// <para>来源：<c>%APPDATA%\XIVLauncherCN\pluginConfigs\Penumbra\active_collections.json</c>
    /// 的 <c>Individuals</c> 数组里 <c>Type == "Player"</c> 且 <c>PlayerName == 她的名字</c>
    /// 的条目（Penumbra 界面里"角色绑定"的存储形态，HomeWorld=65535 = 任意世界）。</para>
    /// <para>只读，不改 Penumbra 的文件；读不到 / 没条目 = <see cref="Guid.Empty"/>（10 秒后重试）。</para>
    /// </summary>
    private Guid ResolveRoleBindingCollection(string npcName)
    {
        if (string.IsNullOrWhiteSpace(npcName))
            return Guid.Empty;

        var now = DateTime.UtcNow;
        if (npcName == _roleName && _roleReadTime != DateTime.MinValue
            && (now - _roleReadTime).TotalSeconds < 10)
        {
            return _roleCollection;
        }

        _roleName       = npcName;
        _roleReadTime   = now;
        _roleCollection = Guid.Empty;

        try
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "XIVLauncherCN", "pluginConfigs", "Penumbra", "active_collections.json");
            if (!File.Exists(path))
                return Guid.Empty;

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("Individuals", out var inds)
                || inds.ValueKind != JsonValueKind.Array)
            {
                return Guid.Empty;
            }

            foreach (var it in inds.EnumerateArray())
            {
                if (it.ValueKind != JsonValueKind.Object)
                    continue;
                if (!it.TryGetProperty("Type", out var type) || type.GetString() != "Player")
                    continue;
                if (!it.TryGetProperty("PlayerName", out var pn) || pn.GetString() != npcName)
                    continue;
                if (it.TryGetProperty("Collection", out var col)
                    && col.GetString() is { } colStr
                    && Guid.TryParse(colStr, out var g)
                    && g != Guid.Empty)
                {
                    _roleCollection = g;
                    break;
                }
            }
        }
        catch
        {
            // 读不到就下个 10 秒再试；绝不因为读盘影响她本人
        }

        return _roleCollection;
    }

    /// <summary>
    /// v0.18.69.30：立刻核对并补写她的名字缓冲（<c>GameObject+0x30</c>），不一致才写。
    ///
    /// <para><b>为什么要在这些时刻紧跟调用：</b>Penumbra 的「角色绑定」是按对象名字匹配
    /// <c>active_collections.json</c> 的 <c>Individuals</c>。它给对象结算分组只发生在
    /// 「认出这个对象」的那一刻 —— 那一瞬间名字是空的（点亮 / 建模 / 换设计把首字节清成 00），
    /// 它就把她当"没名字的对象"记成默认分组，事后名字写回来也不会自己重算（API 回
    /// <c>InvalidIdentifier</c> / <c>读回=对象未被认出</c>），只能人工重新指定/刷新。
    /// 所以每个可能重建绘制或模型的步骤**之后立刻**把名字写回，别让它看到空名字。</para>
    /// </summary>
    private void EnsureNpcName(string stage)
    {
        if (_npc is not { IsAlive: true } handle)
            return;

        var wanted = Core.NpcNaming.ObjectName(_config?.NpcName);
        var found  = Core.NpcNaming.ReadName(handle.Address);
        if (string.Equals(found, wanted, StringComparison.Ordinal))
            return;

        // 追踪 reason 带阶段名（name-watch.txt 里能直接看出是哪一步把名字清掉的）
        Core.NpcNaming.TraceRewrite(handle.Address, stage, wanted, found);
        Core.NpcNaming.WriteName(handle.Address, wanted);
    }

    /// <summary>
    /// v0.18.69.28/29：她的名字刚被补写 / 点亮完成 ——
    /// ① 下一帧立刻回读核对（把计时清零）；② 让 Penumbra 对她重画一次，
    /// 好让「角色绑定」（按名字匹配 collection）重新结算。2 秒内最多一次（见 RedrawThrottled）。
    /// 副 NPC 也走这里（SubNpcManager.OnNameRepaired 指向本方法）。
    /// </summary>
    internal void OnNpcNameRepaired(int objectIndex)
    {
        if (_penumbra is null)
            return;

        _penumbraCheckTimer = 0f;   // 下一帧立刻核对（不等 1s 那一拍）

        if (!_penumbra.IsPenumbraRunning)
            return;

        Core.PenumbraBridge.Trace($"索引={objectIndex} 名字已补写/点亮 → 请求 Redraw");
        _penumbra.RedrawThrottled(objectIndex);
    }

    /// <summary>
    /// v0.18.69.28/29：每秒回读 Penumbra 侧对 <paramref name="objectIndex"/> 的真实指派。
    ///
    /// <para><b>想要哪个分组：</b>优先用 SmartNpc 面板选的「Penumbra 个人分组」；没选就用
    /// Penumbra 自己的「角色绑定」（<see cref="ResolveRoleBindingCollection"/>）。</para>
    /// <para><b>判据</b>（Penumbra 文档）：<c>Valid &amp;&amp; Assigned &amp;&amp; Id == 想要的</c>。</para>
    /// <para>v0.18.69.29：不管有没有选中分组，每秒都把真实回读写进 <c>penumbra-watch.txt</c>
    /// （状态变化才记一行）。用户反馈「刷新后自动被归到默认分组」——这份日志能直接看出
    /// Penumbra 眼里她算不算有效标识、挂的是哪个分组、补挂调用的返回码。</para>
    /// </summary>
    private void VerifyPenumbra(int objectIndex, Guid configCollection)
    {
        if (_penumbra is null)
        {
            const string nullSig = "null";
            if (nullSig != _penumbraLastSig)
            {
                _penumbraLastSig = nullSig;
                Core.PenumbraBridge.Trace($"索引={objectIndex} Penumbra 桥接为空（构造失败？）");
            }
            return;
        }

        // Penumbra 没开/没就绪：不硬调（否则每秒一条异常日志），只记一次现场变化。
        if (!_penumbra.IsPenumbraRunning)
        {
            var offSig = "off:" + _penumbra.LastError;
            if (offSig != _penumbraLastSig)
            {
                _penumbraLastSig = offSig;
                Core.PenumbraBridge.Trace($"索引={objectIndex} Penumbra 未就绪：{_penumbra.LastError}");
            }

            return;
        }

        var wantedName = Core.NpcNaming.ObjectName(_config?.NpcName);
        var nameNow    = _npc is { } h2 ? Core.NpcNaming.ReadName(h2.Address) : string.Empty;
        var roleId     = ResolveRoleBindingCollection(wantedName);
        var wantId     = configCollection != Guid.Empty ? configCollection : roleId;
        var wantSource = configCollection != Guid.Empty ? "面板" : roleId != Guid.Empty ? "角色绑定" : "无";

        var (valid, assigned, curId, curName) = _penumbra.GetAssignment(objectIndex);

        var state = $"{(valid ? 1 : 0)}{(assigned ? 1 : 0)}{curId:N}|{wantId:N}|{nameNow}";
        if (state != _penumbraLastState)
        {
            _penumbraLastState = state;
            Core.PenumbraBridge.Trace(
                $"索引={objectIndex} 回读：valid={(valid ? 1 : 0)} assigned={(assigned ? 1 : 0)} "
                + $"实际={curId.ToString("N")}「{curName}」｜名字={(nameNow == wantedName ? "OK:\"" + nameNow + "\"" : "不符:\"" + nameNow + "\"")}"
                + $"｜目标({wantSource})={(wantId == Guid.Empty ? "无" : wantId.ToString("N") + "「" + _penumbra.Describe(wantId) + "」")}");
        }

        if (wantId == Guid.Empty)
            return;   // 不知道她该挂哪个分组：只观察，不动手

        if (valid && assigned && curId == wantId)
        {
            if (_penumbraWasBad)
            {
                _penumbraWasBad = false;
                Core.PenumbraBridge.Trace($"索引={objectIndex} 回读已对（{wantSource}→「{_penumbra.Describe(wantId)}」）→ Redraw");
                _penumbra.RedrawThrottled(objectIndex, 1.0);
            }
            _penumbraAssignedOnce = true;
            _penumbraWarned = false;
            return;
        }

        _penumbraWasBad = true;

        // 不对（标识无效 / 没指派 / 指派到别的分组）→ 按对象索引显式补挂。
        // allowCreateNew=true：该标识没有个体指派时让 Penumbra 新建一条；
        // allowDelete=false：这里绝不删任何东西。
        var (ok, msg) = _penumbra.AssignToObject(objectIndex, wantId, logInfo: false);
        var actSig = $"{objectIndex}:{wantId:N}:{ok}:{msg}";
        if (actSig != _penumbraLastActionSig)
        {
            _penumbraLastActionSig = actSig;
            Core.PenumbraBridge.Trace(
                $"索引={objectIndex} 补挂({wantSource})「{_penumbra.Describe(wantId)}」({wantId:N}) → "
                + (ok ? "成功" : "失败：" + msg));
        }

        if (ok)
        {
            _penumbra.RedrawThrottled(objectIndex, 1.0);
            _penumbraAssignedOnce = true;
            _penumbraWarned = false;
            _log.Information("[SmartNpc] Penumbra 分组补挂成功（索引 {0}，{1}→「{2}」）：{3}",
                objectIndex, wantSource, _penumbra.Describe(wantId), msg);
        }
        else if (!_penumbraWarned)
        {
            _penumbraWarned = true;   // 每秒会重试，提示只给一次
            _log.Warning("[SmartNpc] Penumbra 分组补挂失败（索引 {0}）：{1}（每秒重试中）", objectIndex, msg);
        }
    }

    /// <summary>她的当前分组状态描述（面板状态行用）。空 = 没挂/查不到。</summary>
    public string PenumbraAssignedName
        => _npc is { IsAlive: true } handle && _penumbra is not null
            ? _penumbra.GetAssignedName(handle.ObjectIndex) ?? string.Empty
            : string.Empty;

    // ── v0.18.57 可选待机姿势（玩家 /pose 的 6 个站立姿势）──

    /// <summary>候选清单缓存（不依赖召唤 —— 面板在她不在场时也要能选）。</summary>
    private List<NpcAnimator.IdleEmoteChoice>? _idleChoices;

    /// <summary>ApplySettings 已推给动画层的姿势序号（-1 = 还没推过；v0.18.58 变化才推）。</summary>
    private int _lastPushedIdleRow = -1;

    /// <summary>ApplySettings 已推给动画层的自动随机开关（和姿势一起做变化检测）。</summary>
    private bool _lastPushedIdleAuto;

    /// <summary>可选待机姿势候选（姿势一~六，= 玩家 /pose 全集）。</summary>
    public IReadOnlyList<NpcAnimator.IdleEmoteChoice> GetIdleEmotes()
    {
        if (_idleChoices is null)
        {
            try { _idleChoices = NpcAnimator.LoadIdleChoices(); }
            catch (Exception ex)
            {
                _log.Error(ex, "[SmartNpc] 待机姿势候选加载失败。");
                _idleChoices = new List<NpcAnimator.IdleEmoteChoice>();
            }
        }

        return _idleChoices;
    }

    /// <summary>设置待机动作（0 = 回游戏默认待机）。记住选择 + 她在场立刻生效。</summary>
    public bool SetIdleEmote(int rowId, string name, out string error)
    {
        if (!HasConfiguration(out error)) return false;

        var choice = rowId == 0 ? null : GetIdleEmotes().FirstOrDefault(c => c.EmoteRowId == rowId);
        if (rowId != 0 && choice is null)
        {
            error = "不认识的待机动作。";
            return false;
        }

        _config.IdleEmoteRowId = rowId;
        _config.IdleEmoteName  = name ?? string.Empty;
        _lastPushedIdleRow = rowId;   // 面板直推过了，别让 ApplySettings 再推一次
        SaveConfig();

        // 她不在场也没关系 —— 下次召唤 ApplySettings 会把配置推给动画层。
        _animator?.SetIdleEmote(choice?.PlayEmoteRow ?? 0,
                                 choice?.LoopTimeline ?? 0,
                                 (ushort)Math.Clamp(rowId, 0, ushort.MaxValue));
        return true;
    }

    internal DesignResult? LastDesign { get; private set; }

    internal void RefreshDesigns() => _glamourer?.RefreshDesigns();

    /// <summary>未召唤时预选。在场时先读取并检查写入结果，失败保留原配置。</summary>
    public bool ApplyDesign(Guid id, string name, out string error)
    {
        if (!HasConfiguration(out error)) return false;

        if (id == Guid.Empty && HasNpc)
            ApplyAppearanceFromPlayer();

        LastDesign = DesignResult.Apply(id, name, HasNpc, _glamourer, _appearance);
        LastDesign.Report(_chat, 0);
        if (LastDesign.Failed)
        {
            error = LastDesign.Detail;
            return false;
        }

        _config.GlamourerDesignId = id;
        _mood.Configure(_config.ShortTermMoodEnabled, _config.NpcName, _config.Persona, id);
        SaveConfig();
        return true;
    }

    /// <summary>手填行走时间轴行号（0 = 交回给自动发现的结果）。</summary>
    public void SetWalkTimeline(int rowId)
    {
        if (_config is not null)
        {
            _config.WalkTimelineId = Math.Clamp(rowId, 0, ushort.MaxValue);
            SaveConfig();
        }

        if (_animator is null)
            return;

        _animator.WalkSpeedScale    = _config?.WalkSpeedScale ?? 1f;    // ⚠️ 之前读的是常量，配置项一直是死的
        _animator.TurnPlaybackSpeed = _config?.TurnPlaybackSpeed ?? 1f;
        _animator.RestoreAutoWalkTimeline(_config?.WalkTimelineId ?? 0);
        _log.Information("[SmartNpc] 行走时间轴设为 #{0}。", _config?.WalkTimelineId ?? 0);
    }

    /// <summary>把配置里记的设计套到她身上（召唤成功后调用）。</summary>
    private void ApplyConfiguredDesign()
    {
        var id = _config?.GlamourerDesignId ?? Guid.Empty;
        LastDesign = id == Guid.Empty ? null
            : DesignResult.Apply(id, string.Empty, HasNpc, _glamourer, _appearance) with { Announce = false };
    }

    /// <summary>把设置窗口里的配置推给各个运行模块（即时生效，不需重新召唤）。</summary>
    public void ApplySettings(Configuration config)
    {
        SettingsChanged = false;
        var settings = config.ForActor();
        _mood.Configure(config.ShortTermMoodEnabled, config.NpcName, config.Persona, config.GlamourerDesignId);
        // 副槽位可以独立召唤，不能等主演员出现后才初始化共享设置。
        Core.NpcEnvironment.HourOverride = config.EorzeaHourOverride;
        Core.NpcEnvironment.DayPhaseSource = config.DayPhaseSource == 1 ? 1 : 0;
        NpcTargetable.FallbackEnabled = config.TargetClickFallback;
        Core.VoiceTuning.Enabled = settings.Voice.Enabled;
        Core.VoiceTuning.PresetId = settings.Voice.Preset;
        Core.VoiceTuning.LineId = settings.Voice.Line;
        Core.BalloonTuning.Enabled = settings.Balloon.Enabled;
        Core.BalloonTuning.Seconds = settings.Balloon.Seconds;
        Core.NpcGesture.ChancePercent = settings.Animation.ActionChance * 100f;
        Core.NpcGesture.MinGapSeconds = config.GestureMinGapSeconds;
        if (_motion is not null)
        {
            // 速度分级。⚠️ 动画播放速度的分母（ReferenceWalkSpeed / ReferenceRunSpeed）
            // 必须和这两个值一致，否则会出现"脚在倒着走"。
            _motion.Configure(settings, _animator?.HasJumpAnim == true, config.MirrorPlayerJump);
            _motion.AvoidNpcs = config.AvoidNpcs;
            _motion.AvoidPlayer = config.AvoidPlayer;
            _motion.TeleportDistance = config.TeleportDistance;
            _motion.FollowHeightLimit = config.FollowHeightLimit;
            _motion.TeleportHeight   = config.TeleportHeight;   // 高差瞬移阈值（面板可调）

            // v0.18.2：卡住多久强制瞬移到玩家身边（0 = 关闭兜底）。
            _motion.StuckTeleportSeconds = config.StuckTeleportSeconds;

            // v0.18.3：承诺式绕行参数（这两项配置在 0.13.0 就存在，现在真正接上了）。
            _motion.DetourDuration = config.DetourDuration;
            _motion.DetourCooldown = config.DetourCooldown;

            // v0.18.4：跟随强度（引力）+ 出生点式瞬移落点。

            _motion.SpawnOffsetBehind = config.SpawnOffsetBehind;
            _motion.SpawnOffsetSide   = config.SpawnOffsetSide;

        }


        if (_brain is not null)
        {
            _brain.AvoidRepeatedLines = config.AvoidRepeatedLines;
            _brain.AutoChatter     = config.AutoChatter;
            _brain.MinIdleSeconds  = config.MinIdleSeconds;
            _brain.MaxIdleSeconds  = config.MaxIdleSeconds;

            // v0.18.45：气泡/台词用的名字 —— 配置名留空回退"她"，不把空串塞进台词前缀。
            var shownName = Core.NpcNaming.EffectiveName(settings.Name, ((NpcBrain.Persona)config.Persona).Pronoun());
            if (_brain.Name != shownName)
                _brain.Name = shownName;

            _brain.PlayerTitle = string.IsNullOrWhiteSpace(config.PlayerTitle)
                ? Core.NpcLines.DefaultTitle
                : config.PlayerTitle.Trim();

            // ── v0.18.51 ──
            // 台词节奏：两句之间的全局最短间隔（0 = 不冷却）。
            _brain.LineCooldownSeconds = settings.Dialogue.Minimum;
            _brain.LineCooldownMaxSeconds = settings.Dialogue.Maximum;
            if (_animator is not null)
            {
                _animator.LipSyncEnabled = settings.Animation.LipSync;
                _animator.RestoreAutoWalkTimeline(config.WalkTimelineId);
                _animator.WalkSpeedScale = config.WalkSpeedScale;
                _animator.TurnPlaybackSpeed = config.TurnPlaybackSpeed;
                _animator.LipFlapSeconds = Math.Clamp(config.LipFlapSeconds, 0.05f, 0.6f);

                // v0.18.57/58 可选待机姿势 + 自动随机：姿势只在"配置变了"时推 ——
                // 动画层开着自动随机时会自己换姿势，每帧硬推会把随机结果打回去。
                _animator.IdleAutoRandom   = config.IdleAutoRandom;
                _animator.IdleRelaxSeconds = Math.Clamp(config.IdleRelaxSeconds, 0f, 600f);   // 下限 0（v0.18.61）
                _animator.IdleSwitchSeconds = Math.Clamp(config.IdleSwitchSeconds, 5f, 600f); // v0.18.66：随机切换间隔（实际下限 5s）

                // v0.18.66：闲聊距离池的「贴身」档阈值接「贴近触发距离」（原 NpcBrain 硬编码 2.2f，
                // 面板滑条管不到闲聊台词 —— 用户实测"贴近触发距离失效"的主因）。
                _brain.NearChatDistance = Math.Clamp(config.CloseTouchDistance, 0.05f, 8f);
                var idleRow = Math.Clamp(config.IdleEmoteRowId, 0, ushort.MaxValue);
                if (idleRow != _lastPushedIdleRow || config.IdleAutoRandom != _lastPushedIdleAuto)
                {
                    var idleChoice = idleRow == 0 ? null : GetIdleEmotes().FirstOrDefault(c => c.EmoteRowId == idleRow);
                    _animator.SetIdleEmote(idleChoice?.PlayEmoteRow ?? 0,
                                           idleChoice?.LoopTimeline ?? 0,
                                           (ushort)idleRow);
                    _lastPushedIdleRow  = idleRow;
                    _lastPushedIdleAuto = config.IdleAutoRandom;
                }
            }

            // 配置里的人格才是权威（面板选过的、关游戏重开都还在）。
            if (Enum.IsDefined(typeof(NpcBrain.Persona), config.Persona)
                && (int)_brain.CurrentPersona != config.Persona)
            {
                _brain.SetPersona((NpcBrain.Persona)config.Persona, speak: false);
            }
        }

        // 行为系统：注意放在 <see cref="NpcBrain"/> 之后 —— 人格会影响跟随距离，
        // 而行为层是站在"跟随距离"之上的更高一层，得等下面这些都定好了再推。
        ApplyBehaviourSettings(config);

        // 显示名由已校验对象的 UpdateActors 同步，输入与其余设置共用 QueueSave。

        // ── v0.18.69.22：副 NPC 设置转发（内部有变更侦测，每帧调也无害）──
        SubNpcs?.ApplySettings(config);
    }

    /// <summary>把行为系统相关的配置推给 <see cref="NpcBehavior"/>。</summary>
    private void ApplyBehaviourSettings(Configuration config)
    {
        if (_behaviour is null)
            return;

        _behaviour.Enabled = !_afk.Active && BrainTuning.BehaviourEnabled;
        _behaviour.RunDistance     = config.RunDistance;
        _behaviour.WalkDistance    = config.WalkDistance;
        _behaviour.StrayDistance   = config.StrayDistance;
        _behaviour.VerticalArriveDistance = config.VerticalArriveDistance;
        _behaviour.SecondaryArriveDistance = config.SecondaryArriveDistance;
        _behaviour.ArriveDistance  = config.ArriveDistance;   // ⚠️ 之前读的是常量，配置项一直是死的
        _behaviour.SetRoamInterval(config.RoamIntervalMin, config.RoamIntervalMax);
        _behaviour.RoamRange       = Math.Clamp(config.RoamRange, 1f, 30f);
        _behaviour.RoamMin         = Math.Clamp(config.RoamMin, .5f, _behaviour.RoamRange - .5f);
        // 待机小动作的频率（v0.14.0）：这两个是"她有多爱动"最直接的旋钮，
        // 用户明确要留着，所以从常量改回读配置，常量只当兜底。
        var gestureMin = config.IdleGestureMin > 0 ? config.IdleGestureMin : BehaviourTuning.IdleGestureMin;
        var gestureMax = config.IdleGestureMax > 0 ? config.IdleGestureMax : BehaviourTuning.IdleGestureMax;
        _behaviour.IdleGestureMin  = gestureMin;
        _behaviour.IdleGestureMax  = MathF.Max(gestureMax, gestureMin + 1f);
        _behaviour.LookAroundAfter = config.LookAroundAfter;   // ⚠️ 之前读的是常量，配置项一直是死的
        _behaviour.ChatTriggerIdle = config.ChatTriggerIdle;

        (_behaviour.FollowBehind, _behaviour.FollowSide) = config.FollowCenter();
        _behaviour.FollowRadius = config.FollowRadius;
        _behaviour.AvoidPlayer = config.AvoidPlayer;

        // v0.17.6：跟随触发距离（面板可调）+ 开关B的行为层入口。
        _behaviour.FollowAgainDistance = config.FollowAgainDistance;

        // v0.18.2：「移动起来就打断动作」这个开关已删除。
        // 它和"铁律 Paused=动作中"天生冲突：打断 → 计时归零 → 停顿条件解除 →
        // 她又开始走 → 动作又满足"她停着才插"的门槛 → 再插 → 再断，拉锯成抽搐。
        // 现在只有一条规则：**做动作时就是站着**，动作播完自然再走。
        _behaviour.GesturesWhileMoving = !config.BlockGesturesWhileMoving;
    }

    internal void SummonTeam()
    {
        if (!HasNpc) Summon();
        SubNpcs?.SummonEnabled();
    }

    internal void DismissTeam()
    {
        Social.Stop();
        _autoSummonArmed = false;
        SubNpcs?.DismissAll();
        Dismiss();
    }

    public void ToggleSummon()
    {
        if (HasNpc)
            Dismiss();
        else
            Summon();
    }

    /// <summary>换区自动重召唤的倒计时（秒）。&gt;0 = 等待中；到 0 自动召唤。</summary>
    private float _respawnTimer;

    /// <summary>插件启动后的一次性武装标记（v0.18.69.20 自动召唤）。首帧消费。</summary>
    private bool _autoSummonArmed = true;

    // ── v0.18.69.21 挂机模式 ──
    private readonly NpcAfkRest _afk = new();
    private Vector3 _afkLastPos;             // 最近一次达到唤醒阈值的玩家位置
    private bool _afkPosValid;
    private uint _afkLastCondBits;           // 上一帧玩家状态位快照（变化 = 有操作）
    private ushort _afkSeenEmoteId;          // 上次见过的玩家表情（新表情 = 有操作）

    /// <summary>挂机检测要盯的玩家状态：任何一个翻转都算"有操作"。</summary>
    private static readonly ConditionFlag[] AfkWatchFlags =
    [
        ConditionFlag.InCombat,
        ConditionFlag.Mounted,
        ConditionFlag.Crafting,
        ConditionFlag.ExecutingCraftingAction,
        ConditionFlag.Gathering,
        ConditionFlag.ExecutingGatheringAction,
        ConditionFlag.Fishing,
        ConditionFlag.OccupiedInEvent,
        ConditionFlag.OccupiedInQuestEvent,
        ConditionFlag.BetweenAreas,
        ConditionFlag.WaitingForDuty,
    ];

    public void Summon(bool announce = true)
    {
        if (HasNpc)
        {
            _log.Information("[SmartNpc] 已经有一个 NPC 了。");
            return;
        }

        // 插件初始化失败时，指令仍可用。先确认服务已就绪再创建原生对象。
        if (_data is null || _config is null)
        {
            _log.Warning("[SmartNpc] 召唤失败：配置或游戏数据尚未就绪。");
            if (announce) _chat?.PrintError("[SmartNpc] 配置或游戏数据尚未就绪。");
            return;
        }

        _respawnTimer = 0f;   // 任何一次召唤都取消等待中的自动重召唤
        ResetAfkState();      // 重新召唤：挂机状态清零，重新计时
        _playerGait.Reset();

        if (!NpcFactory.TrySpawn(false, out var handle, out var error))
        {
            _log.Error("[SmartNpc] 创建失败：{0}", error);
            if (announce)
                NpcFeedback.CreationFailed(_chat, 0, error);
            Diag?.Write(BuildDiagnostics("召唤失败：" + error));
            return;
        }

        _npc        = handle;
        _slappyCompatibility = NpcSlappyCompatibility.Missing("等待绘制对象");
        _slappyProbeTimer = 0f;
        _appearance = new NpcAppearance(_log);
        _motion     = new NpcMotion();
        _animator   = new NpcAnimator(_log, _data);
        _animator.Diag = _diag;   // v0.18.64：姿势管线关键行落盘（重召唤时 Diag 可能早已赋值）
        _lastPushedIdleRow = -1;   // 新动画层，配置姿势必须重新推一遍（v0.18.58）
            _brain      = new NpcBrain(_log, _animator, _mood);
        _behaviour  = new NpcBehavior(_log);

        // v0.17.8：避障卡住时的跳跃 → 动画层播跳跃时间轴。
        _motion.OnJump = () => _animator?.PlayJump();

        // v0.18.9：跳跃三段动画 —— 起跳(31) / 空中下落(32) / 落地(33)。
        // v0.18.13：到顶不再直接切 32 —— 32 的唯一正点是"31 播完"（槽位轮询）；
        // apex 只做记录 + 扫描异常时的兜底（见 NpcAnimator.Update）。
        _motion.OnJumpFalling = () => _animator?.NotifyJumpApex();
        _motion.OnJumpLanded  = () => _animator?.PlayJumpLand();

        _appearance.Bind(handle);

        // v0.18.69.30：对象一造出来就先把名字写好（赶在 Penumbra 认出她之前 —— 它按名字匹配角色绑定）
        EnsureNpcName("创建");

        // v0.18.55：Penumbra 个人分组 —— 必须赶在 PrepareModel **之前**挂，
        // 这样她的资源从第一次加载起就按该分组解析，天然生效、无需补 redraw。
        var penumbraId = _config?.PenumbraCollectionId ?? Guid.Empty;
        if (penumbraId != Guid.Empty && _penumbra is not null)
        {
            var (ok, msg) = _penumbra.AssignToObject(handle.ObjectIndex, penumbraId);
            Core.PenumbraBridge.Trace(
                $"召唤 索引={handle.ObjectIndex} 挂「{_config?.PenumbraCollectionName ?? penumbraId.ToString("N")}」({penumbraId:N}) → {(ok ? "成功" : "失败：" + msg)}");
            _penumbraAssignedOnce = ok;
            _penumbraCheckTimer   = 0f;   // 召唤后下一帧就回读一次，确认 Penumbra 真的认了
            _penumbraLastSig      = ok ? "ok" : string.Empty;
            _penumbraLastState    = string.Empty;
            _penumbraLastActionSig = string.Empty;
            _penumbraWasBad       = false;
            _penumbraWarned       = false;
        }

        // v0.18.51：把 Emote 表里的真实动作名灌给语义动作匹配器 ——
        // 它只认"表里真的存在"的名字，没灌过的话所有台词都匹配不到动作（退化成只说话）。
        Core.NpcGesture.Initialize(_animator.AvailableActions);
        DumpActionNames();

        ApplySettings(_config!);
        EnsureNpcName("设置后");
        _animator.Bind(handle);
        _brain.Bind(handle);

        _log.Information("[SmartNpc] 已创建 NPC：{0}｜游戏算出的可用索引={1}｜实得索引={2}｜创建瞬间类型={3}",
                         handle, NpcFactory.LastNextAvailableIndex, NpcFactory.LastSpawnIndex, NpcFactory.CreatedKind);

        // 放到玩家身边（v0.18.3：落点偏移可在面板自定义，不再死钉在玩家坐标上）。
        var player = _objectTable?.LocalPlayer;
        if (player is not null)
        {
            var at  = player.Position;
            var cfg = _config!;

            // 以玩家朝向为基准：身后 SpawnOffsetBehind 米、侧向 SpawnOffsetSide 米。
            var yaw   = player.Rotation;
            var fwd   = new System.Numerics.Vector3(MathF.Sin(yaw), 0f, MathF.Cos(yaw));
            var right = new System.Numerics.Vector3(fwd.Z, 0f, -fwd.X);

            var px = at.X - fwd.X * cfg.SpawnOffsetBehind + right.X * cfg.SpawnOffsetSide;
            var pz = at.Z - fwd.Z * cfg.SpawnOffsetBehind + right.Z * cfg.SpawnOffsetSide;

            var py = NpcGround.Resolve(px, pz, at.Y);
            if (!float.IsFinite(py) || MathF.Abs(py - at.Y) > 6f)
                py = at.Y;

            // ⚠️ 不穿墙红线：出生点若被墙挡（玩家贴墙站时偏移点会在墙里），
            // 退回玩家脚下 —— 那里必然可站立，绝不出生在几何体里。
            var ox   = px - at.X;
            var oz   = pz - at.Z;
            var olen = MathF.Sqrt(ox * ox + oz * oz);

            if (olen > 0.05f
                && NpcAvoidance.RaycastPath(
                    new System.Numerics.Vector3(at.X, at.Y, at.Z),
                    new System.Numerics.Vector3(ox / olen, 0f, oz / olen),
                    olen + 0.2f,
                    out _))
            {
                px = at.X;
                pz = at.Z;
                py = at.Y;
            }

            NpcFactory.TeleportTo(handle, new FFXIVClientStructs.FFXIV.Common.Math.Vector3(px, py, pz), 0f);
            handle.TerritoryId = _clientState?.TerritoryType ?? 0;
        }

        // ⚠️ 顺序决定成败：**先写模型，再请求绘制**。
        //
        // 刚创建出来的 actor 是空壳（没有任何模型），游戏不会为它构建绘制对象，
        // 于是 DrawObject 永远是空、IsReadyToDraw() 永远 false。
        // 先等绘制、后写模型 = 死锁（实测：卡满超时，日志「绘制对象=空」）。
        var prepared = _appearance.PrepareModel(player?.Address ?? nint.Zero,
                                               Core.BrainTuning.CopyPlayerOnSummon);
        if (!prepared)
        {
            _log.Warning("[SmartNpc] 模型准备失败（拿不到玩家或对象已失效），仍继续尝试点亮。");
        }

        // v0.18.69.30：建模/重建模型会清名字缓冲 → 立刻补写，别让 Penumbra 在空名字时认出她
        EnsureNpcName("建模后");

        // ⚠️ 而且**不能在这里用 IFramework.RunOnTick**：召唤是玩家点按钮/输指令触发的，
        // 那时不在 framework 线程上，RunOnTick 的回调根本不会被执行（实测：日志只有"已创建"，
        // 后面什么都没有）。所以这里只**记下状态**，由每帧回调 OnFrameworkUpdate 去推进。
        _spawnDraw = new NpcFactory.SpawnDrawState();

        // 召唤成功后：如果配置里记了 Glamourer 设计，就直接套上。
        ApplyConfiguredDesign();
        EnsureNpcName("套设计后");   // v0.18.69.30：Glamourer 换装/重建也会清名字

        // 能看到但点不到 → 走 v0.18.37 的统一出口（并且**强制**留一行采样：
        // 这一行就是"刚召唤出来"那一瞬间的现场，和换区之后的现场对照用）。
        NpcTargetable.Apply(
            (GameObject*)handle.Address,
            player is not null && player.Address != nint.Zero ? (GameObject*)player.Address : null,
            IsTargetableByPlayer(_config?.TargetableByPlayer ?? true),
            forceTrace: true,
            ourIndex: handle.ObjectIndex);

        // 嗓音预设：造出来就先写一次（之后每帧保持）。
        if (VoiceTuning.PresetId > 0)
            NpcVoice.ApplyPreset((Character*)handle.Address, VoiceTuning.PresetId);

        EnsureNpcName("点亮前");   // v0.18.69.30：点亮（EnableDraw）前最后确认一次名字在位
    }

    public void Dismiss()
    {
        _respawnTimer = 0f;   // 手动送走：绝不能被自动重召唤"复活"
        ResetAfkState();
        _playerGait.Reset();
        _framework?.Update -= OnFrameworkUpdate;

        if (_npc is { } handle && handle.IsAlive)
        {
            // v0.18.55：先解绑 Penumbra 个人分组（趁她还在对象表里），
            // 再销毁 —— 否则 Penumbra 会留一条指向已销毁对象的指派。
            if ((_config?.PenumbraCollectionId ?? Guid.Empty) != Guid.Empty && _penumbra is not null)
                _penumbra.ClearObject(handle.ObjectIndex);

            _penumbraAssignedOnce = false;
            _penumbraWarned       = false;
            _penumbraLastSig      = string.Empty;
            _penumbraLastState    = string.Empty;
            _penumbraLastActionSig = string.Empty;
            _penumbraWasBad       = false;
            _penumbraCheckTimer   = 0f;

            NpcFactory.Despawn(handle);
            _log.Information("[SmartNpc] 已销毁 NPC。");
        }

        _npc        = null;
        _slappyCompatibility = NpcSlappyCompatibility.Missing("尚未召唤");
        _slappyProbeTimer = 0f;
        _spawnDraw  = null;
        _appearance = null;
        LastDesign  = null;
        _motion?.Reset();
        _motion     = null;
        _animator   = null;
        _brain      = null;
        _behaviour  = null;

        NpcHousing.Reset();   // 家具圆缓存一并清掉（v0.18.17）

        _framework?.Update += OnFrameworkUpdate;
        Diag?.Write(BuildDiagnostics("已让 NPC 离开"));
    }

    /// <summary>把玩家当前的外观复制一份给她（最省心的默认长相）。</summary>
    public void ApplyAppearanceFromPlayer()
    {
        if (_npc is null || _appearance is null || _objectTable?.LocalPlayer is not { } player)
            return;

        if (player.Address == nint.Zero) return;
        LastDesign = null;
        var (customize, equipment) = NpcAppearance.CopyFromPlayer((FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)player.Address);
        _appearance.Apply(customize, equipment);
        _log.Information("[SmartNpc] 已套用玩家外观。");
    }

    /// <summary>裸体（无装备），便于确认骨架是否正确。</summary>
    public void ApplyAppearanceNaked()
    {
        if (_npc is null || _appearance is null)
            return;

        LastDesign = null;
        _appearance.Apply(NpcAppearance.DefaultCustomize(), new byte[NpcAppearance.EquipmentLength]);
        _log.Information("[SmartNpc] 已重置为默认体型与裸装。");
    }

    public void SetPersona(string persona)
    {
        if (!Enum.TryParse<NpcBrain.Persona>(persona, out var parsed) || !Enum.IsDefined(parsed))
        {
            _log.Information("[SmartNpc] 未知人格：{0}（可选：{1}）", persona, string.Join(" / ", NpcPersonas.Names));
            return;
        }

        // 未召唤时也允许预设性格，只有在场时才播放开场白。
        _brain?.SetPersona(parsed);

        // ⚠️ 必须把选择写回配置。以前只改脑子、不写配置，
        // 于是界面上那个勾永远停在旧的那一项 —— 用户点谁都像"选不上"。
        if (_config is not null && _config.Persona != (int)parsed)
        {
            _config.Persona = (int)parsed;
            SaveConfig();
        }

        // 人格换了，跟随距离跟着变（安静的人会跟你保持距离）。
        if (_behaviour is not null && _config is not null)
            (_behaviour.FollowBehind, _behaviour.FollowSide) = _config.FollowCenter();
    }

    /// <summary>打开控制面板（供指令与右键菜单调用）。</summary>
    public Action? OpenPanelRequested { get; set; }

    public void OpenPanel() => OpenPanelRequested?.Invoke();

    /// <summary>
    /// 立刻停止当前动作（面板按钮 / <c>/smartnpc stop</c>）。
    /// </summary>
    /// <param name="quiet">
    /// <b>true = 不往聊天栏说话</b>。
    ///
    /// ⚠️ 内部自动打断（"你在走、得跟上"）必须传 true —— 那个判定是<b>每帧</b>
    /// 都可能成立的，一旦说话就会疯狂刷屏（用户实测反馈的「已停止，回到站姿」
    /// 满屏刷的元凶）。只有玩家主动点面板按钮 / 输指令时才允许提示。
    /// </param>
    public void StopAction(bool quiet = false)
    {
        if (!HasNpc || _animator is null)
        {
            if (!quiet)
                _chat?.Print("[SmartNpc] 现在没有 NPC。");
            return;
        }

        var stopped = _animator.Stop();
        _brain?.CancelSpeaking();   // ⚠️ 连"说话停走"的 2.2 秒墙一起拆，否则打断不彻底
        _log.Information("[SmartNpc] 停止动作：{0}", stopped ? "已还原待机" : "本来就没有动作在播");

        if (!quiet)
            _chat?.Print(stopped ? "[SmartNpc] 已停止，回到站姿。" : "[SmartNpc] 现在没有动作在播。");
    }

    /// <summary>
    /// 面板「试说一句」（v0.18.50）：不挑时机、不看开关，立刻说一句指定类别的台词。
    /// 主要用于听感校对 —— 不用等到真的下雨 / 真的进战斗才知道她会说啥。
    /// </summary>
    public void TrySpeak(TryTopic topic) => InteractionBrain?.TrySpeak(topic);

    internal NpcBrain? InteractionBrain
        => HasNpc && _spawnDraw == null && _invalidFrames == 0 ? _brain : null;

    // 互动与移动必须来自同一个在场实例。点击时再解析一次，防止重召后复用地址。
    internal (NpcBrain? Brain, NpcMotion? Motion) InteractionAt(nint address)
    {
        if (address == 0 || CombatTargetingBlocked) return default;
        if (address == NpcAddress) return (InteractionBrain, _motion);
        if (SubNpcs is { } manager)
            for (int slot = 0; slot < Configuration.SubNpcSlotCount; slot++)
                if (address == manager.NpcAddressOf(slot))
                    return (manager.InteractionBrain(slot), manager.MotionOf(slot));
        return default;
    }

    internal string SelectMainNpc()
    {
        if (CombatTargetingBlocked) return "战斗中已禁选 SNPC";
        if (_npc is not { IsAlive: true } npc || _invalidFrames != 0) return "NPC 不在场";
        var objects = ClientObjectManager.Instance();
        var current = objects == null ? null : objects->GetObjectByIndex(npc.ObjectIndex);
        return (nint)current == npc.Address ? NpcTargetable.SelectNow(&current->GameObject) : "NPC 不在场";
    }

    /// <summary>打个招呼：随机挑一句开场白 + 一个动作。</summary>
    public void Greet()
    {
        if (!HasNpc || _brain is null)
            return;

        _brain.Greet();
    }

    // ── v0.18.51 右键菜单的互动项 ──────────────────────────────────
    //
    // 用户要求：右键菜单里除了「打个招呼」「打开面板」，还要有「询问天气」「询问时间」
    // 这类主动互动。这里每一项都对应 NpcLines.Ask 的一个桶。

    /// <summary>问她现在什么天气 —— 她会用游戏里那个真实名词回答（"碧空""薄雾"）。</summary>
    public void AskWeather() => Ask(Core.NpcLines.Ask.问天气);

    /// <summary>问她现在几点 —— 艾欧泽亚时间的小时数（或现实时间，看配置）。</summary>
    public void AskTime() => Ask(Core.NpcLines.Ask.问时间);

    /// <summary>问她心情怎么样。</summary>
    public void AskMood() => Ask(Core.NpcLines.Ask.问心情);

    /// <summary>夸夸她。</summary>
    public void Praise() => Ask(Core.NpcLines.Ask.被夸奖);

    /// <summary>跟她说谢谢。</summary>
    public void Thank() => Ask(Core.NpcLines.Ask.被道谢);

    /// <summary>摸摸她的头。</summary>
    public void PatHead() => Ask(Core.NpcLines.Ask.被摸头);

    /// <summary>让她坐下歇一会儿。</summary>
    public void Rest() => Ask(Core.NpcLines.Ask.歇息);

    /// <summary>道别台词结束后送走此角色。</summary>
    public void Farewell() => Ask(Core.NpcLines.Ask.告别);

    private void Ask(Core.NpcLines.Ask topic)
    {
        if (_brain != null) AskAt(NpcAddress, _brain, topic);
    }

    // 菜单在上一帧创建。即使地址复用也不能把命令交给另一个召唤实例。
    internal bool AskAt(nint address, NpcBrain expected, NpcLines.Ask topic)
    {
        var (brain, motion) = InteractionAt(address);
        if (brain == null || brain != expected) return false;
        if (topic is NpcLines.Ask.歇息 or NpcLines.Ask.告别 &&
            (motion == null || !brain.CanControl(motion) ||
             topic == NpcLines.Ask.歇息 && (motion.IsJumping || motion.Calling || motion.WaitingHere))) return false;
        return brain.AskInScene(topic, motion, _condition?[ConditionFlag.InCombat] == true);
    }

    /// <summary>
    /// 只读诊断：把她此刻的"可绘制性"打进日志。
    ///
    /// 刻意<b>不创建也不销毁</b>任何对象 —— 出问题时按一下，
    /// 日志里就有索引 / 类型 / 就绪 / 绘制对象 / 渲染标志 / 模型 / 坐标，
    /// 足够判断卡在"没模型"、"没绘制对象"还是"有绘制对象但不可见"。
    /// </summary>
    public void LogDiagnostics()
    {
        var report = BuildDiagnostics("手动诊断");

        // ⚠️ 写自己的文件 —— Dalamud 日志到 100MB 就停了，写进去也看不到。
        Diag?.Write(report);
        _log.Information("[SmartNpc] 诊断已写入 {0}", Diag?.FilePath ?? "（诊断文件不可用）");
        _log.Information("[SmartNpc] {0}", report);
        _chat?.Print($"[SmartNpc] 诊断已写入：{Diag?.FilePath ?? "（不可用）"}");
    }

    /// <summary>
    /// 一份能独立回答"卡在哪一步"的状态报告。刻意写得啰嗦一点：
    /// 排查时最有价值的是**逐项把值打出来**，而不是一句"没找到"。
    /// </summary>
    private string BuildDiagnostics(string reason)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("原因=").AppendLine(reason);
        sb.Append("版本=").AppendLine(Plugin.DisplayVersion);
        sb.Append("心跳帧=").Append(_frames).Append("｜帧间隔=").AppendLine(_delta.ToString("0.000"));
        sb.Append("有无 NPC=").Append(HasNpc).AppendLine();
        sb.Append("本地玩家=").Append(_objectTable?.LocalPlayer is { } p
            ? $"地址=0x{p.Address:X} 坐标={p.Position}"
            : "（取不到）").AppendLine();

        if (_npc is { } handle)
        {
            sb.Append("NPC=").AppendLine(handle.ToString());
            sb.Append("  快照｜").AppendLine(NpcFactory.Describe(handle));
            sb.Append("  点亮状态机=").AppendLine(_spawnDraw is null ? "（已结束）" : "进行中");

            // v0.18.37：「能不能被选中」的一整套状态 —— 排查"选不中"的第一现场。
            sb.Append("  可选中｜TS=0x").Append(NpcTargetable.LastStatus.ToString("X2"))
              .Append("（写前 0x").Append(NpcTargetable.LastBefore.ToString("X2")).Append("）")
              .Append(" GetIsTargetable=").Append(NpcTargetable.LastIsTargetable)
              .AppendLine();
            sb.Append("  点击兜底｜接管 ").Append(NpcTargetable.FallbackHits)
              .Append(" 次｜最近：").AppendLine(NpcTargetable.FallbackLast);
            sb.Append("  Slappy｜").AppendLine(_slappyCompatibility.Summary);
        }
        else
        {
            sb.Append("对象表下一个可用索引=").AppendLine(NpcFactory.LastNextAvailableIndex.ToString());
        }

        if (_motion is not null)
            sb.Append("移动：姿态=").Append(_motion.CurrentGait)
              .Append(" 移动中=").Append(_motion.IsMoving)
              .Append(" 外部接管=").Append(_motion.ExternallyMoved ? "是" : "否")
              .Append("（").Append(_motion.ExternalControlReason).Append('）')
              .Append(" 碰撞采样失败=").Append(_motion.CollisionFailed)
              .Append(" 动画=").Append(_animator?.ControlSummary)
              .Append(" 速度=").Append(_motion.CurrentSpeed.ToString("0.00"))
              .Append("（玩家 ").Append(_playerGait.Speed.ToString("0.0"))
              .Append(" × 倍率 ").Append(_motion.SpeedScale.ToString("0.0"))
              .Append("）")
              .Append(" 朝向=").Append(_motion.CurrentRotation.ToString("0.00"))
              .Append(" 贴地Y=").AppendLine(_npc is null ? "—"
                        : ((GameObject*)_npc.Address)->Position.Y.ToString("0.00"));

        if (_brain is not null)
            sb.Append("人格=").Append(_brain.CurrentPersona)
              .Append(" 情境=").Append(_brain.CurrentScene)
              .Append(" 说话中=").Append(_brain.IsSpeaking)
              .Append(" 称谓=").AppendLine(_brain.PlayerTitle);

        // v0.18.50：游戏内天气 / 时段的**原始读数**（分错类时一眼看得出原因）。
        sb.Append("环境｜").AppendLine(Core.NpcEnvironment.Describe());

        // 行为层：排查"她怎么不动了"时，这一行最有用——
        // 能直接看出她是卡在"跟随"（在追）、"游荡"（自己走了）、"搭话"还是"警戒"。
        if (_behaviour is not null)
            sb.Append("行为=").Append(_behaviour.Describe())
              .Append(" 启用=").Append(_behaviour.Enabled)
              .Append(" 起跑=").Append(_behaviour.RunDistance.ToString("0.0"))
              .Append(" 降回走=").Append(_behaviour.WalkDistance.ToString("0.0"))
              .Append(" 跟丢=").Append(_behaviour.StrayDistance.ToString("0.0"))
              .Append(" 游荡=").Append(_behaviour.RoamMin.ToString("0.0"))
              .Append("~").Append(_behaviour.RoamRange.ToString("0.0"))
              .AppendLine(" 米");

        sb.Append("玩家速度=").Append(_playerGait.Speed.ToString("0.00")).AppendLine(" 米/秒");

        if (_animator is not null)
        {
            sb.Append("动画：走路时间轴=#").Append(_animator.WalkTimeline)
              .Append("（来源=").Append(_animator.WalkTimelineSource).Append("）")
              .Append("｜奔跑时间轴=#").Append(_animator.RunTimeline)
              .Append("（来源=").Append(_animator.RunTimelineSource).Append("）")
              .Append(" 走路中=").Append(_animator.IsWalking)
              .Append(" 奔跑中=").Append(_animator.IsRunning)
              .Append(" 当前动作=").Append(_animator.CurrentAction ?? "（无）")
              // v0.18.15：排查"脚下常驻踩水涟漪"——Mode 被 Swimming 化会直接解释它
              .Append("｜Mode=").Append(_animator.ActualMode)
              .Append(" Base=").Append(_animator.ActualBaseOverride)
              .AppendLine();

        // v0.16.6 诊断：把转身相关的**真实**状态写进诊断文件，
        // 用来定位"转身动作中途断掉"究竟是谁干的 —— 不再靠猜。
        sb.Append("转身诊断：转身中=").Append(_turningActive)
          .Append(" 模式=").Append(_overflowMode)
          .Append(" 剩余=").Append(_turningTimeout.ToString("0.0"))
          .Append(" BaseOverride(游戏实际值)=").AppendLine(_animator.ActualBaseOverride.ToString());
        }

        sb.Append("Glamourer 可用=").AppendLine(GlamourerAvailable.ToString());
        return sb.ToString();
    }

    /// <summary>给设置面板用：当前玩家速度、她的速度与姿态（纯读取，不改状态）。</summary>
    public void DescribeSpeed(out float playerSpeed, out float herSpeed, out string gait)
    {
        playerSpeed = _playerGait.Speed;
        herSpeed    = _motion?.CurrentSpeed ?? 0f;
        gait        = _motion?.CurrentGait.ToString() ?? "（无）";
    }

    /// <summary>给设置面板用：走 / 跑动作的行号与来源（纯读取，不改状态）。</summary>
    public void DescribeTimelines(out int walk, out int run, out string walkSrc, out string runSrc)
    {
        walk    = _animator?.WalkTimeline ?? 0;
        run     = _animator?.RunTimeline ?? 0;
        walkSrc = _animator?.WalkTimelineSource ?? "未知";
        runSrc  = _animator?.RunTimelineSource ?? "未知";
    }

    public void Say(string text)
    {
        if (HasNpc && _brain is not null)
            _brain.Speak(text);
        else
            _log.Information("[SmartNpc]（还没有 NPC，无法说话）");
    }

    // ── v0.18.69.21 挂机模式 ──────────────────────────────────────
    //
    // 检测：位置位移 / 状态位翻转 / 新表情动作，任一发生 = "玩家有操作"。
    // 超时进入：她坐下（姿势同款两段式）+ 全部自动台词静默 + 行为系统停摆（不游荡不搭话）。
    // 退出：玩家一动立刻起身，一切恢复。

    // 以最近一次有效位移为基准。低速或高帧率移动也能累计跨过 5 厘米。
    private bool SamplePlayerActivity(Vector3 playerPos, nint playerAddress)
    {
        var activity = !_afkPosValid || Vector3.DistanceSquared(playerPos, _afkLastPos) > .0025f;
        if (activity) _afkLastPos = playerPos;
        _afkPosValid = true;

        // 2) 状态位：战斗/骑乘/采集/事件等任一翻转算操作
        if (_condition is not null)
        {
            uint bits = 0;
            for (var i = 0; i < AfkWatchFlags.Length; i++)
                if (_condition[AfkWatchFlags[i]])
                    bits |= 1u << i;
            if (bits != _afkLastCondBits)
            {
                _afkLastCondBits = bits;
                activity = true;
            }
        }

        // 表情结束也要记下零值，下一次重复同一表情仍应唤醒。
        try
        {
            var emote = ((Character*)playerAddress)->EmoteController.EmoteId;
            if (emote != 0 && emote != _afkSeenEmoteId) activity = true;
            _afkSeenEmoteId = emote;
        }
        catch { /* 读取失败时仍用位移和状态判断。 */ }
        return activity;
    }

    private void EnterAfk()
    {
        _log.Information("[SmartNpc] 进入挂机模式（无操作 {0:F0} 秒）。", _config?.AfkTimeoutSeconds ?? 300f);
        Diag?.Write(BuildDiagnostics("进入挂机模式"));
    }

    private void ResetAfkState() => _afk.Reset(_behaviour);

    public void Emote(string name)
    {
        if (HasNpc && _animator is not null)
            _animator.Play(name);
        else
            _log.Information("[SmartNpc]（还没有 NPC，无法做动作）");
    }

    public void PrintStatus()
    {
        if (!HasNpc || _npc is null)
        {
            _log.Information("[SmartNpc] 当前没有 NPC。");
            return;
        }

        _log.Information("[SmartNpc] {0}｜实体 {1}｜区域 {2}", _npc, _npc.EntityId, _npc.TerritoryId);
        _log.Information("[SmartNpc] 行为：{0}", _behaviour?.Describe() ?? "（无）");
        _log.Information("[SmartNpc] 移动：{0}｜{1:0.00} 米/秒",
                         _motion?.CurrentGait ?? Gait.站立, _motion?.CurrentSpeed ?? 0f);
        _log.Information("[SmartNpc] Slappy：{0}｜外部接管={1}",
                         _slappyCompatibility.Summary, _motion?.ExternallyMoved == true ? "是" : "否");
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        try { UpdateActors(); }
        finally
        {
            if (_delta > 0)
            {
                _mood.EndFrame();
                SubNpcs?.EndMoodFrame();
                _slappy?.Publish(_delta);
            }
        }
    }

    private void UpdateActors()
    {
        // 先算 delta，再更新 _lastTime —— 顺序反了 delta 就恒为 0。
        var now = _clock.Elapsed.TotalSeconds;
        _delta    = (float)Math.Clamp(now - _lastTime, 0, 0.25);
        _lastTime = now;

        // ⚠️ 心跳必须先于任何 return —— 它要能证明"每帧回调到底有没有在跑"。
        // 没有 NPC 时也要写，否则"召唤没反应"和"插件根本没驱动"会混成一团。
        if (_delta <= 0) return;
        // 说话动作共用一次间隔，与当前召唤了几个角色无关。
        NpcGesture.Tick(FrameDelta);
        TickSave(FrameDelta);
        _frames++;
        var player0 = _objectTable?.LocalPlayer;

        // 每帧重建整张 Guests 列表。Slappy 的接口是整批替换，且只接受
        // 200–239 的本地演员索引。不要把 SmartNpc 的世界对象索引改写到
        // GPose 区间，普通对象仍由姿势/位移探针接管。
        _slappy?.BeginFrame();
        if (player0 is not null && player0.Address != nint.Zero)
            NpcMaskProbe.Tick(_delta, player0.Position);

        // ── v0.18.50 游戏内天气 / 时段取样 ──
        // ⚠️ 必须放在所有提前 return **之前**：她不在场时面板也要显示当前天气与艾时。
        // 内部 1 秒节流，代价可以忽略。
        Core.NpcEnvironment.Update(_data, _delta, _clientState?.TerritoryType ?? 0);

        // ── #5 可被选中为目标（v0.18.35 引入，v0.18.37 重写）──
        //
        // 用户实测「刚召唤出来选不中，换区之后才行」—— 说明只写
        // TargetableStatus 的 IsTargetable 位（0x02）不够，游戏判定"能不能选"
        // 还看 ReadyToDraw(0x40) 等别的位。v0.18.37 起：
        //   ① 以**本地玩家为基准**补齐位（玩家必然可选中，所以照抄他的位最稳）；
        //   ② 把 TargetableStatus / 三个目标状态字节 / 距离 / 可见性 / GetIsTargetable()
        //      的「她 vs 玩家」对照落盘 target-trace.txt —— 换区前后各留一段，
        //      哪一位不一样就是哪一位在作祟。不靠猜。
        // 放在所有提前 return 之前：她刚被造出来、还在等点亮时也要保持。
        //
        // ⚡ v0.18.69.31：碰她任何字段之前，先确认她真的还在对象表里（ClientObjectManager 与创建同源）。
        // 这一段每帧都会调原生：Targetable.Apply / TickClick / TraceDeselect（→ IsObjectOnScreen /
        // IsObjectInViewRange）/ 名字读写 / NpcVoice / NpcBalloon。游戏销毁对象（换区 / 被清理）后
        // 内存先被清空（GameObject 首 8 字节 vtable 指针 = 0），而下方的 60 帧失效校验排在这一段之后
        // —— crash-20261219_224152 实测：TraceDeselect → IsObjectOnScreen → `call [rax+0x178]`
        // 时 rax = [npc] = 0 → 读 0x178 访问冲突（0xC0000005）；历史 crashhandler 同栈 9 次。
        // 这里先用同一张表验一次；不在表里就整段跳过（下面的失效计数与自动重召唤照常接管）。
        var npcObjectPresent = false;
        if (_npc is { } guardHandle && guardHandle.IsAlive && guardHandle.Address != nint.Zero)
        {
            var guardCom = ClientObjectManager.Instance();
            var guardObj = guardCom is null ? null : guardCom->GetObjectByIndex(guardHandle.ObjectIndex);
            npcObjectPresent = guardObj is not null && (nint)guardObj == guardHandle.Address;
        }

        if (!npcObjectPresent) _plateVisible = false;
        if (Diag is not null && _frames % 1800 == 0 && (_npc is null || npcObjectPresent))
            Diag.Write(BuildDiagnostics("周期心跳（每 1800 帧）"));

        if (_npc is { } npcHandle && npcHandle.IsAlive && npcHandle.Address != nint.Zero && npcObjectPresent)
        {
            var npcGo = (GameObject*)npcHandle.Address;
            var playerGo = player0 is not null && player0.Address != nint.Zero
                ? (GameObject*)player0.Address
                : null;

            NpcTargetable.Apply(npcGo, playerGo, IsTargetableByPlayer(_config?.TargetableByPlayer ?? true),
                                ourIndex: npcHandle.ObjectIndex);

            if (CombatTargetingBlocked)
                NpcTargetable.ReleaseSelection(Plugin.TargetManager, npcHandle.Address);

            // v0.18.41 根因取证：记录「选中她 → 被游戏自动取消」的瞬间状态（纯日志）
            NpcTargetable.TraceDeselect(npcGo);

            // v0.18.43 根因探针：ObjectArrays（GID 排序注册表）状态 —— 游戏选中
            // 走"按 GID 解析"，解析失败=点不中；SetHardTarget(NULL)=清目标。纯只读。
            NpcRegistryProbe.Tick(npcGo, playerGo);

            // v0.18.48《冒险者》取证：目标栏 addon 的文本节点 + 她的字段原始值（纯只读）。
            // v0.18.46/47 两轮都在她身上找《冒险者》全落空；exe 里也 0 命中 ⇒ 文本来自 exd，
            // 只能在 UI 层看清楚到底渲染了什么。落盘 target-ui.txt。
            NpcTargetUiProbe.Tick(npcGo);

            // 嗓音预设每帧保持：换装 / 模型重建会把 VoiceId 冲回外观来源的值。
            if (VoiceTuning.PresetId > 0)
                NpcVoice.ApplyPreset((Character*)npcHandle.Address, VoiceTuning.PresetId);

            var nameDraw = npcGo->DrawObject;
            SyncPrimaryName(npcHandle, nameDraw != null && nameDraw->IsVisible, _delta);

            // ── v0.18.69.28/29：Penumbra 分组核对（每秒，**始终运行**）──
            // 想要的分组：面板选的（config.PenumbraCollectionId）优先，没选就用 Penumbra 自己的
            // 「角色绑定」（ResolveRoleBindingCollection 读 active_collections.json）。
            // 不管有没有目标都回读并记 penumbra-watch.txt（变化才记），用来直接看清
            // 「刷新后被归到默认分组」时 Penumbra 眼里的 valid/assigned/分组 id。
            _penumbraCheckTimer -= _delta;
            if (_penumbraCheckTimer <= 0f)
            {
                _penumbraCheckTimer = PenumbraCheckSeconds;
                VerifyPenumbra(npcHandle.ObjectIndex, _config?.PenumbraCollectionId ?? Guid.Empty);
            }

            // v0.18.49 气泡生命周期由我们托管：到点 / 换人（换区重召唤）就收回。
            NpcBalloon.Tick((Character*)npcHandle.Address);
        }
        else
        {
            // 她不在了（送走 / 判死）—— 气泡必须跟着一起没，绝不能挂在野指针上。
            NpcBalloon.Tick(null);
        }

        // ── 副 NPC 每帧驱动（v0.18.69.22）──
        // ⚠️ 必须放在主 NPC 的所有提前 return 之前：主 NPC 不在场 / 点亮中 / 判死帧，
        // 副 NPC 都要照常被驱动，否则主 NPC 一送走副 NPC 就全部僵住。
        float? mirrorJump = null;
        _npcGroup.Clear();
        Social.BeginFrame();
        var playerActive = true;
        // 共享输入必须先于任一槽位驱动。只有副 NPC 在场时也要刷新家具。
        if (player0 is not null && player0.Address != nint.Zero && _objectTable is not null
            && (npcObjectPresent || SubNpcs?.HasLiveActor == true))
        {
            _slappy?.Sample(FrameDelta);
            _slappy?.SampleLeader(player0.Address);
            NpcFactory.LocalPlayerAddress = player0.Address;
            var pos = player0.Position;
            NpcHousing.Tick(FrameDelta, _objectTable, pos, _npc?.Address ?? 0);
            var zone = _clientState?.TerritoryType ?? 0;
            _playerGait.Sample(pos, FrameDelta, zone);
            playerActive = SamplePlayerActivity(pos, player0.Address);
            // 所有槽在移动前取同一份位置，避免把先更新的副 NPC 当成已经多走一帧。
            if (SubNpcs is { HasLiveActor: true } companions)
            {
                if (npcObjectPresent && _motion != null && _spawnDraw == null
                    && _lastTerritory == zone && _npc is { } leader && leader.Address != player0.Address)
                    _npcGroup.Add(0, _motion, NpcMotion.ToNumerics(((GameObject*)leader.Address)->Position));
                companions.CollectPositions(_npcGroup, player0.Address, zone, Social);
            }
            if ((npcObjectPresent && _motion is { FollowEnabled: true, MirrorJumpEnabled: true })
                || SubNpcs?.HasJumpFollower == true)
                mirrorJump = _playerJump.Sample(zone, pos.Y, NpcGround.Resolve(pos.X, pos.Z, pos.Y),
                    FrameDelta, _playerGait.RawSpeed, _condition?[ConditionFlag.Mounted] ?? false);
            else
                _playerJump.Reset();
        }
        else
        {
            _playerGait.Reset();
            _playerJump.Reset();
            _afkPosValid = false;
        }
        // 主副槽共享同一帧采样。仅有副 NPC 时也要调度，先于所有移动和自动台词。
        if (_config != null)
        {
            var zone = _clientState?.TerritoryType ?? 0;
            if (npcObjectPresent && _npc is { IsAlive: true } primary && primary.Address != player0?.Address
                && _spawnDraw == null && _lastTerritory == zone && _motion != null && _animator != null && _brain != null)
                Social.Observe(0, primary, _motion, _animator, _brain,
                    NpcMotion.ToNumerics(((GameObject*)primary.Address)->Position),
                    !_config.JoinSocial || _settleTimer > 0 || _afk.Automatic || _invalidFrames > 0, _config.WeatherLines, _config.DayPhaseLines, _config.IdleActions, ((GameObject*)primary.Address)->Height);
            var blocked = player0 == null || player0.Address == nint.Zero || player0.CurrentHp == 0
                || _condition?[ConditionFlag.WatchingCutscene] == true
                || _condition?[ConditionFlag.WatchingCutscene78] == true
                || _condition?[ConditionFlag.Jumping] == true;
            if (!blocked && (_config.SocialEnabled || Social.Busy))
                foreach (var flag in AfkWatchFlags)
                    if (flag != ConditionFlag.WaitingForDuty && _condition?[flag] == true) { blocked = true; break; }
            Social.Update(_config, zone, player0?.Position ?? default, FrameDelta, blocked,
                _playerGait.RawSpeed > .25f || mirrorJump.HasValue, NpcEnvironment.SocialWeatherId);
        }
        SubNpcs?.Tick(FrameDelta, mirrorJump, playerActive);

        // 主副均完成当帧对象校验后，只采样一次鼠标。仅有副 NPC 也能响应。
        var clickList = stackalloc GameObject*[Configuration.ActorCount];
        var clickN = 0;
        if (npcObjectPresent && _npc is { IsAlive: true } main
            && IsTargetableByPlayer(_config?.TargetableByPlayer ?? true))
            clickList[clickN++] = (GameObject*)main.Address;
        if (SubNpcs != null)
            clickN += SubNpcs.FillTargetableList(clickList + clickN, Configuration.ActorCount - clickN);
        NpcTargetable.TickClick(clickList, clickN);

        // ── 插件加载自动召唤（v0.18.69.20）──
        // 一次性武装：复用换区重召唤的 _respawnTimer 通道 —— 它天然满足全部约束：
        // 玩家未进世界不召唤（条件里有 LocalPlayer）、手动送走 Dismiss 清零即取消、
        // 手动召唤 Summon 也清零即取消。之后与换区重召唤行为完全一致。
        // ⚠️ v0.18.69.24 修正：原版"首帧武装"在标题/选人画面就把一次性机会烧掉了
        // （插件随启动器加载，那时 LocalPlayer 还是 null；3 秒倒计时在进世界前空转完，
        //   到点条件永不满足 —— 用户实测「副 NPC 会自动召唤而主 NPC 不会」即此根因，
        //   副 NPC 是等本地玩家存在那一帧才武装的）。改成同款时机：玩家进世界才武装。
        if (_autoSummonArmed)
        {
            var lp0 = _objectTable?.LocalPlayer;
            if (lp0 is not null && lp0.Address != nint.Zero)
            {
                _autoSummonArmed = false;
                if (_config?.AutoSummonOnLoad == true && _respawnTimer <= 0f)
                {
                    _respawnTimer = Math.Clamp(_config?.AutoRespawnDelay ?? 3f, 2f, 15f);
                    _log.Information("[SmartNpc] 自动召唤已武装：进游戏世界后 {0:F1}s 召唤。", _respawnTimer);
                }
            }
        }

        // ── 换区自动重召唤（v0.17.8）──
        // 必须在 _npc 空检查**之前**推进：判死后 _npc 就是空的。
        // 只在"没有 NPC、且不是手动送走的状态"下倒计时到点召唤。
        if (_respawnTimer > 0f)
        {
            _respawnTimer -= _delta;

            if (_respawnTimer <= 0f && _npc is null && _objectTable?.LocalPlayer is not null)
            {
                _log.Information("[SmartNpc] 自动重新召唤（换区跟随）。");
                Summon(announce: false);
            }
        }

        if (_npc is null || !_npc.IsAlive || _objectTable is null)
            return;

        var player = _objectTable.LocalPlayer;
        if (player is null || player.Address == nint.Zero)
            return;

        // 每帧把玩家地址喂给工厂：造人时的第③道闸要用它确认"拿到的不是玩家"。
        // ⚠️⚠️ v0.17.7：每帧验证她真的还活着 —— 但必须用**游戏原生**的对象管理器。
        //
        // 血泪史：
        //   · v0.17.5 之前不验证 → 换区后缓存地址变野指针，IsAlive 只查"地址非零"
        //     照样 true → C0000005 崩了两回（crash-20261008180932 / 181414）。
        //   · v0.17.6 改用 Dalamud 的 IObjectTable 验证 → **它查不到（或地址对不上）
        //     我们自建的 EventNpc**，每帧都误判死亡 → 插件第一帧就停止驱动
        //     → 她呆立原地、一秒后"消失了请重新召唤"（用户实测）。
        //
        // ClientObjectManager 是**创建她的同一张表**（NpcFactory.TrySpawn 用的就是它），
        // GetObjectByIndex 与创建时同源，这才靠得住。
        //
        // 另外验证失败**不再立刻判死**：连续 60 帧（约 1 秒）都失败才算 ——
        // 换区瞬间对象表会有短暂空窗，立即判死会把"能自愈的抖动"升级成"人没了"。
        // 失败帧里不驱动、不碰任何指针，动画层保持冻结（防野指针写入）。
        var com = ClientObjectManager.Instance();
        var rawObj = com is null ? null : com->GetObjectByIndex(_npc.ObjectIndex);
        if (rawObj is null || (nint)rawObj != _npc.Address)
        {
            _brain?.CancelInteraction();
            _invalidFrames++;
            _animator?.FreezeFor(2);

            if (_invalidFrames > 60)
            {
                _log.Warning("[SmartNpc] NPC 对象已失效（换区或被游戏清理），已停止驱动，请重新召唤。");
                NpcBalloon.Forget(_npc.Address);
                _animator?.Silence();     // 只清托管状态，绝不碰原生字段
                _appearance = null;
                LastDesign  = null;
                _motion?.Reset();
                _motion     = null;
                _animator   = null;
                _brain      = null;
                _behaviour  = null;
                _spawnDraw  = null;
                _npc        = null;
                _slappyCompatibility = NpcSlappyCompatibility.Missing("对象已失效");
                _slappyProbeTimer = 0f;
                _invalidFrames = 0;
                NpcHousing.Reset();   // 家具圆缓存一并清掉（v0.18.17）

                // ⚠️ v0.17.8：自动重召唤 —— 每次换区都要手动点一次太麻烦（用户反馈）。
                // 等区域加载稳定后在玩家身边重新出现。
                ResetAfkState();   // 换区：挂机坐姿/静音一并清零，重新计时
                if (_config?.AutoRespawnAfterZoneChange ?? true)
                {
                    _respawnTimer = Math.Clamp(_config?.AutoRespawnDelay ?? 3f, 1f, 15f);
                }
            }

            return;
        }

        _invalidFrames = 0;

        NpcFactory.LocalPlayerAddress = player.Address;

        // 推进「点亮绘制」的分帧状态机。
        if (_spawnDraw is not null && _npc is not null)
        {
            var spawnDone = _spawnDraw.Step(_npc, out var ok, out var message);

            // v0.18.69.30：点亮期间 EnableDraw / 游戏重建绘制对象会把名字首字节清成 00 ——
            // 每帧紧跟状态机之后立刻核对补写（不等上一段每帧核对的下一帧），
            // 尽量让名字空着的窗口缩到"同一帧内已写回"，不给 Penumbra 拿空名字认出她的机会。
            EnsureNpcName("点亮中");

            if (!spawnDone)
                return;

            _spawnDraw = null;
            Diag?.Write(BuildDiagnostics(ok ? "点亮成功" : "点亮失败：" + message));

            // v0.18.69.30：点亮完成这一刻再确认一次（成败都要 —— 失败时对象也重建过绘制字段）
            EnsureNpcName("点亮完成");

            // ⚠️ v0.18.69.27/28：点亮过程会重建绘制/外观，名字缓冲就在这一刻被清成空
            // （副 NPC 0.18.69.24 已踩过同一个坑）。每帧的名字核对下一帧立刻补写；
            // 这里再让 Penumbra 重算一次该对象的 collection —— 点亮期名字为空时它可能已经
            // 给角色绑定结算错了，不重画就一直挂着默认分组（用户"人工重新指定才生效"）。
            OnNpcNameRepaired(_npc.ObjectIndex);

            // v0.18.37：点亮是"她真正出现在世界上"的那一刻 —— 强制留一行对照采样。
            NpcTargetable.Apply(
                (GameObject*)_npc.Address,
                player is not null && player.Address != nint.Zero ? (GameObject*)player.Address : null,
                IsTargetableByPlayer(_config?.TargetableByPlayer ?? true),
                forceTrace: true,
                ourIndex: _npc.ObjectIndex);

            // ⚠️ v0.18.17 站稳窗口：点亮一结束动画系统未必已接管（走路指令写进去
            // 也可能不生效），此刻开跑必然是"没腿的平移"。压 1.2 秒让她先站定。
            _settleTimer = SettleSeconds;

            // v0.18.21：站稳之后还要等"动画真的接上"才开始位移（见 _animWait 注释）。
            _animWait = 0f;

            // v0.18.18：同刻开始 5 秒平移取证（见 _slideTraceFrames 注释）。
            _slideTraceFrames = 300;

            if (ok)
            {
                _log.Information("[SmartNpc] {0} {1}", _npc, message);
            }
            else
            {
                // ⚠️ 失败时**不销毁**：留着她，面板上的「抄玩家外观 / 重置为裸装」
                // 还能再触发一次重建绘制，等于给一个不用重开游戏的重试入口。
                _log.Error("[SmartNpc] {0} 点亮失败：{1}", _npc, message);
                NpcFeedback.DisplayFailed(_chat, message);
            }

            return;
        }

        if (_npc is not { IsAlive: true } || _npc.Address != (nint)rawObj) return;

        var playerPos = player.Position;

        // ── 平移取证（v0.18.18）──
        // 放在点亮检查之后：点亮期间每帧提前 return，取证只需要"出现之后"的数据。
        if (_slideTraceFrames > 0)
        {
            _slideTraceFrames--;
            TraceSlideFrame(300 - _slideTraceFrames);
        }


        var territory = _clientState?.TerritoryType ?? 0;
        if (_motion is not null)
            _motion.PlayerSpeed = _playerGait.Speed;

        // 玩家的朝向（站位要相对**玩家朝向**算，不能相对 NPC 自己——那会绕圈）。
        var playerRotation = ((GameObject*)player.Address)->Rotation;

        // 她到玩家的水平距离：行为层要拿它做决策，移动层要拿它算速度。
        var here       = NpcMotion.ToNumerics(((GameObject*)_npc.Address)->Position);
        var toPlayer   = playerPos - here;
        var playerDist = new Vector3(toPlayer.X, 0f, toPlayer.Z).Length();

        _animator?.TickFreeze();

        // 换区检测：她会被游戏搬到新区域，"玩家静止了多久"这个计时必须清零，
        // 不然换完区她会觉得玩家一直站着没动，立刻凑过来搭话（很蠢）。
        //
        // ⚠️⚠️ v0.17.6：旧版用 _npc.TerritoryId 做对比——那是**召唤时写进去的缓存**，
        // 之后从不更新，所以 `territory != _lastTerritory` 永远不成立，
        // 整个换区复位是死代码（这也是换区崩溃长期没被发现的原因之一）。
        // 现在直接用客户端状态的 TerritoryType。
        if (_lastTerritory == 0)
        {
            _lastTerritory = territory;
        }
        else if (territory != _lastTerritory)
        {
            _lastTerritory = territory;
            _behaviour?.NotifyZoneChanged();
            _brain?.ResetScene();

            // v0.18.50：天气 / 时段换区后重新取，并且不算"变化"（否则一进新图就连说两句）。
            Core.NpcEnvironment.ResetZone();
            ResetLineTriggers();

            // ⚠️ 移动层与避障层也要复位：
            //   · 不清速度 → 换完区她带着上一段的速度继续冲；
            _motion?.Reset();
            NpcHousing.Reset();       // 上一张地图的家具圆在新地图上不存在（v0.18.17）

            // ⚠️ 崩溃主修：动画模块进入冻结窗口 ——
            // 接下来 ~2 秒内 SetWalking / SetTurning / PlayByTimeline / Stop
            // 全部只清托管记账、不写任何原生字段（见 NpcAnimator.Frozen）。
            // loading 期间游戏正在销毁重建角色，此时碰它的动画系统 = C0000005。
            _animator?.Silence();
            ResetAfkState();

            _log.Debug("[SmartNpc] 换区（#{0}），行为 / 移动状态已复位，动画冻结 2 秒。", territory);

            // 换区这一帧到此为止：对象表还不稳定，别继续驱动她。
            return;
        }

        // 仅在本帧创建表、地址与区域均已验证后才允许自行送走。
        if (_brain != null && _motion != null && _brain.FinishFarewell(FrameDelta, _motion))
        {
            Dismiss();
            return;
        }

        // 地址和换区检查通过后推进重建，移动暂停时也要能完成或超时。
        if (_appearance?.TickRebuild() is bool visibleHuman && LastDesign is { } design)
            LastDesign = design.Complete(visibleHuman, _chat, 0);

        // 只有有效且已点亮的角色可以在本帧进入演员列表。变装、换区和冻结期间暂停。
        var share = _config?.OfferToSlappy() == true;
        _slappyProbeTimer -= _delta;
        if (_slappyProbeTimer <= 0f || share || _motion?.Actor.Selected == true)
        {
            _slappyProbeTimer = 0.5f;
            _slappyCompatibility = _animator is { Frozen: false }
                ? NpcSlappyCompatibilityProbe.Check(_npc)
                : NpcSlappyCompatibility.Missing("等待换区完成");
        }
        if (share)
            _slappy?.Offer(0, rawObj->ObjectIndex, _npc.Address, _objectTable, _slappyCompatibility);
        if (_motion != null) _motion.Actor.Ready = _slappyCompatibility.Ready;

        if (_config != null && _motion != null && _behaviour != null && _animator != null && _brain != null)
        {
            var wasResting = _afk.Automatic;
            _afk.Update(playerActive, FrameDelta, _config.AfkModeEnabled, _config.AfkTimeoutSeconds,
                _motion, _behaviour, _brain, _animator, playerDist);
            _brain.UpdateMood(_motion, territory, playerDist, toPlayer.Y, FrameDelta, _afk.Active,
                _settleTimer > 0 || _appearance?.Rebuilding == true || player.CurrentHp == 0);
            _brain.SuppressGestureAndChatter = _afk.Active || _motion.Calling || _motion.WaitingHere
                || _config.BlockGesturesWhileMoving && _playerGait.RawSpeed > .25f;
            if (_afk.Automatic && !wasResting) EnterAfk();
            else if (!_afk.Automatic && wasResting)
            {
                _log.Information("[SmartNpc] 挂机结束。");
                Diag?.Write(BuildDiagnostics("退出挂机模式"));
            }
            if (_afk.Active || _motion.Calling) mirrorJump = null;
        }

        // ── 决策 → 避障 → 执行 ──
        //
        // ⚠️ 三层的顺序是这个设计的全部意义，不能调换：
        //   行为层：决定「现在该干什么、去哪」，产出**世界坐标**的 MoveGoal；
        //   避障层：把「直线走过去」修正成「绕开挡路的东西」；
        //   移动层：把目标变成真实的位移 + 朝向 + 动画。
        // 旧版把决策和执行揉在一起时，决策刚算出的"想去的点"下一帧就被跟随公式
        // 覆盖掉了 —— 于是任何一点自主性都写不进去。
        if (_behaviour is not null)
        {
            _behaviour.TrackPlayerStillness(playerPos, FrameDelta);

            _behaviour.PlayerInCombat = _condition?[ConditionFlag.InCombat] ?? false;

            // 制作 / 采集时玩家正忙，她凑过来搭话很讨嫌（还会挡视野）→ 归为"劳作"。
            // ⚠️ 枚举名是 Crafting / ExecutingCraftingAction，**没有** IsCrafting（那是想当然）。
            // 制作台/采集点打开时是 Crafting+Gathering，动手过程中才切到 Executing*Action；
            // 两个都要查，只查一个会在"已经在做了"的时候漏判。
            _behaviour.PlayerIsCrafting =
                (_condition?[ConditionFlag.Crafting] ?? false)
             || (_condition?[ConditionFlag.ExecutingCraftingAction] ?? false)
             || (_condition?[ConditionFlag.Gathering] ?? false)
             || (_condition?[ConditionFlag.ExecutingGatheringAction] ?? false)
             || (_condition?[ConditionFlag.Fishing] ?? false);

            _behaviour.Update(playerDist, FrameDelta, _motion?.CurrentSpeed ?? 0, _playerGait.Velocity,
                _motion is { CanRoam: true, Calling: false, Socializing: false } && _animator is { Frozen: false });

            // 关键：目标点是**世界坐标**，而且"选点"与"走向点"分离 ——
            // 选完就认准那个坐标走到底，下一帧不会重置。
            var goal = _motion is { Calling: true } or { Socializing: true } ? new MoveGoal(here, Gait.站立, here.Y)
                : _behaviour.Goal(here, playerPos, playerRotation, playerDist,
                    _animator is { Frozen: false } ? _motion : null);

            // 玩家自己就在跑 → 她也跟着小跑。
            // 不这样写的话，只有"被拉开"才会跑：站着不动时你一开跑，
            // 她还是走路姿态 → 播 walk 动画，人在平移腿在小步迈，很假。
            if (goal.Gait != Gait.站立 && _playerGait.IsRunning)
                goal = goal with { Gait = Core.Gait.奔跑 };

            // 朝向：站着时看着玩家（观望状态额外加一个来回摆的偏角，
            // 不然"环顾"只是播了个动作、身体还钉在你身上）；
            // 一旦走起来，移动层内部会改成面朝前进方向。
            //
            // ⚠️ v0.16.1 回滚：上一版把这条改成"身体别转、交给头部 LookAt"，
            // 实测**适得其反** —— 游戏并不为我们自造的 EventNpc 执行 LookAt 求解，
            // 头不会转，而身体又被禁止转 → 她彻底不看玩家了（比原来还差）。
            // 先恢复"整个身体对准玩家"这个至少能让她看着你的行为，
            // 真正的头部 IK 要按 AQuestReborn 的做法另做，不能靠猜字段硬写。
            var toPlayerYaw = MathF.Atan2(playerPos.X - here.X, playerPos.Z - here.Z);

            // v0.16.2：头/眼超转幅、且随机选中了"转身追" → 让她把身体真的转过去。
            // AllowFullTurn 会解除 NpcMotion 的站定限幅，于是她是转过去的（带转身动作），
            // 而不是被硬掰成一个平移旋转。
            var turnBody = !_afk.Active && _overflowMode == 2;

            if (_motion is not null)
                _motion.AllowFullTurn = turnBody;

            // 只转头眼时保持身体朝向。实际转身由移动层统一请求踱步。
            var facing = turnBody ? toPlayerYaw
                                  : (_motion?.CurrentRotation ?? toPlayerYaw);

            if (_motion is not null)
            {
                // ⚠️ v0.17.1：动作与移动**互斥** ——
                // 边做动作边移动 = 表情通路(AnimLock+BaseOverride)和走路动画互相抢 = 必然平移。
                // 规则：做动作就不移动；一旦需要跟随（离你超过到位距离）就打断动作。
                var actionBusy = _motion.ActionBlocksMovement(_animator, mirrorJump);

                // ⚠️⚠️ v0.17.4 铁律：动作播放期间**永远**不允许移动 —— 无条件。
                // 用户原话："仍然不允许边走边做"。
                // 这条不是开关能关掉的：表情通路(AnimLock+BaseOverride)和走路动画
                // 互相抢的结果必然是平移，所以"做动作→人停下"是物理层面的强制，
                // 开关只决定**动作什么时候开始 / 什么时候被打断**（见下面两个开关）。
                //
                // v0.18.17：站稳窗口（点亮刚结束）同样禁止移动 —— 那个窗口里走路
                // 动画还没接管，一动就是"没腿的平移"（换区重召唤后最明显）。
                var settling = _settleTimer > 0f;
                if (settling)
                {
                    _settleTimer -= FrameDelta;

                    // v0.18.19：玩家已经走远/在移动 → 提前结束站稳。
                    // slide-trace 实锤：她站满 1.2 秒的代价是差距拉开到 6 米，
                    // 之后必然是一段 9 m/s 的滑行冲刺。她出现时玩家根本没在看
                    // "站姿"，看的是"赶紧跟上"——差距控制优先于站稳仪式感。
                    if (playerDist > 2.5f || _playerGait.RawSpeed > 0.8f)
                        _settleTimer = 0f;
                }

                // ⚠️⚠️ v0.18.21 动画接管控闸：站稳窗口到期**不直接放行** ——
                // 先问动画层"我写进去的值留住了吗"，没留住就继续站（最多 4 秒）。
                // 这是 v0.18.17~20 一直差的那 1 秒：靠固定时间永远猜不准模型何时就绪。
                var animReady = _animator?.AnimationConfirmed ?? false;
                if (!animReady && _animWait < AnimWaitMaxSeconds)
                    _animWait += FrameDelta;

                var waitingAnim = !animReady && _animWait < AnimWaitMaxSeconds;

                // v0.18.69.21：挂机中冻结移动驱动 —— Enabled=false 仍是「跟随」态，
                // 她与跟随点有半米内偏差时会走两步微调 → ApplyAuthority 移动接管
                // 清掉坐姿循环基底 → "坐下去又站起来"。挂机 = 钉在原地，自愈兜底。
                _motion.SetPause(settling, waitingAnim, _brain?.IsSpeaking == true, actionBusy, _afk.Active);


                // ⚠️ 动作刚结束的那一帧：清掉时间轴记账。
                // StopAction 清了 BaseOverride，但 _locoTimeline 记账还留着旧值，
                // SetWalking 会误判"已在播"而不重播 → 动作切回跟随的瞬间平移。
                if (_wasActionBusy && !actionBusy)
                    _animator?.ResetLocomotionBookkeeping();
                _wasActionBusy = actionBusy;

                //
                // ⚠️ v0.18.2：「移动起来就打断动作」的开关与整段打断逻辑**已删除**。
                //
                // 删它的理由不是它"不好用"，而是它<b>在结构上必然制造抖动</b>：
                //   打断 → 动作计时归零 → 下面铁律 `Paused = actionBusy` 解除
                //        → 她重新判定为"在移动" → 而插动作的门槛要求"她站着"
                //        → 但她已经站住了 → 立刻插新动作 → 又被打断 → ……
                // trace-action.txt 里每 1~2 秒一个 PLAY 的循环就是这个。
                //
                // 现在语义干净得多：<b>做动作就站着做完</b>，做完自然接着走。
                // 代价是"玩家已经跑了、她还在把 2 秒的点头做完"才开始跟，
                // 但这个代价换来的是不会抽搐，用户明确选择了这条（"你完全不会写这个"）。
                // 真正的"跟不上"兜底改由 NpcMotion.StuckTeleportSeconds 负责。
                //

                // 警戒时步子放慢一点 —— 不是跑，是"贴过来但别冲过来"。
                var configuredSpeedScale = Math.Clamp(_config?.SpeedScale ?? 1f, 0.25f, 3f);
                _motion.SpeedScale = _behaviour.Current == NpcBehavior.Behaviour.警戒
                    ? configuredSpeedScale * 0.85f
                    : configuredSpeedScale;

                // ⚠️ v0.18.2：喂玩家位置 —— "卡住太久瞬移到你身边"的落点靠它。
                _motion.PlayerPosition = playerPos;
                _motion.PlayerRotation = player.Rotation;   // v0.18.4：出生点式落点的朝向基准

                if (_animator is null || !_motion.Update(_npc, goal, facing, FrameDelta, _animator, _slappy, mirrorJump))
                    return;
                if (_motion.SecondaryReached) _behaviour.SettleSecondary(here);
                if (_motion.ObstaclePending && _brain != null) _brain.SuppressGestureAndChatter = true;
                _motion.ReportStall(_log, 0, territory, goal, FrameDelta);
                if (_motion.JustReleased) _behaviour.Reset();
            }
        }

        // 原地转身由 NpcMotion.Update 根据本帧实际转角提交，主副 NPC 共用。
        // 走路 / 奔跑 / 待机动画（跟随 / 移动的执行层算出来的姿态）。
        if (_motion is not null && _animator is not null)
        {
            _animator.SetWalking(_motion.IsMoving, _motion.CurrentSpeed, _motion.CurrentGait);
            _afk.ApplyPose(_animator, FrameDelta, _log, 0);
        }

        //
        // ⚠️⚠️ v0.18.0 动画权威出口 —— 每帧无条件落地一次。
        //
        // 放在全帧<b>最后</b>（所有记账都写完、brain 也插完动作之后）：
        // 这样它读到的"当前该播什么"才是本帧的最终结论，
        // 也就不存在"两条通路谁后跑谁生效"的竞争。
        //
        // 这一行是整个"打断"与"边走边做"问题的答案：
        //   · 移动时 → 只写走路时间轴 → 表情字段即便残留也不可见（无法边走边做）
        //   · 停下且计时归零（被打断）→ 立刻落回待机 → 表现为"动作被截停"
        //   · 停下且有计时 → 写表情时间轴 → 表情真的播出来
        //
        if (_motion is not null && _animator is not null)
            _animator.ApplyAuthority(_motion.IsMoving, _motion.CurrentSpeed, _motion.CurrentGait);

        // 头部 / 视线：站定时让她用头/眼睛看向你（而不是整个人拧过去）。
        // 走起来时收回来，免得边走边扭头。
        // 外部接管时也不碰（别和对方的摆位 / 姿势抢头颈）。
        if (_motion is null || !_motion.ExternallyMoved)
            ApplyHeadLook(playerDist, playerPos, player.EntityId);

        // ── 逐帧诊断流水 ──
        // ⚠️ 默认**关闭**（v0.16.9：定位完成后按要求停用并删除了 turn-trace.txt）。
        // 需要复查"动画被谁清掉"时，在设置里打开「转身逐帧诊断」即可重新生成。
        if (_config?.TurnTraceDebug ?? false)
        {
            if (_turningActive)
                _turnTraceTail = 20;

            if (_turningActive || _turnTraceTail > 0)
            {
                TraceTurn();
                if (!_turningActive)
                    _turnTraceTail--;
            }
        }

        // 待机 / 观望时随机插一个小动作，让她看起来是"活着的"。
        // ⚠️ 必须在走路动画<b>之后</b>判断：站着才播小动作，走路时播动作会互相打断。
        //
        // ⚠️ v0.17.2：这里插完动作后必须**立刻再刹一次车**。
        // 移动（_motion.Update）在帧中段已经跑完了，那时 `Paused` 还是 false，
        // 于是她这一帧已经把位移走出去了 —— 表情是帧末才播的，
        // 表现就是"她又边走边做动作了"。
        // 补一句 Paused=true 至少能让**下一帧**立刻停住（原本要等一整帧，
        // 期间还在滑）。真正彻底的解决方案是让闲聊在移动之前问"我能不能现在开口"，
        // 那要求把 brain 的计时挪到帧首，风险大，先这样挡住观感。
        // 待机 / 观望时随机插一个小动作，让她看起来是"活着的"。
        //
        // ⚠️⚠️ v0.17.15（trace-action.txt 实锤的"边走边做动作"真凶）：
        // 「移动打断动作」开启时，这里必须同时看**玩家是否在移动**——
        //
        //   她做动作 → 玩家走 → 打断（A）→ 她被铁律摁停的那一帧 IsMoving=false
        //   → 本门槛"站着才插"恰好满足 → 立刻插新动作 → 又被打断 → 又插……
        //
        //   trace-action.txt 里每 1~2 秒一个 PLAY（点头/行礼/挠头轮播）就是这个循环。
        //   A 开关的完整语义是"移动起来就打断 + **不再插新的**"，缺了后半句就是拉锯。
        //
        // 玩家停下后（rawSpeed 回落），小动作自然恢复。
        var blockWhileMoving = _config?.BlockGesturesWhileMoving ?? true;
        var playerMoving = _playerGait.RawSpeed > 0.25f;

        var gestureGate = blockWhileMoving
            ? (_motion is { IsMoving: false } && !playerMoving)   // 站定 且 玩家没在走
            : !playerMoving;                                       // A 开：玩家走时永不插

        if (_behaviour is not null && _animator is not null
            && !_afk.Active && _motion?.Calling != true && _motion?.Socializing != true && gestureGate && _motion is not ({ IsJumping: true } or { ObstaclePending: true }) && (_config?.IdleActions ?? true)
            && (_motion is null || !_motion.ExternallyMoved)   // v0.18.69.32：外部接管时别插小动作
            && !_animator.IsTurning   // ⚠️ 转身途中别插小动作：它走表情通路，会把转身动作冲掉
            && (!_mood.Enabled || _mood.Active && _motion is { IsMoving: false }
                && !_behaviour.PlayerInCombat && _animator.CanPlayMoodGesture && _brain?.CanControl(_motion) == true)
            && _brain?.CanStartIdleGesture(_npc.Address) == true
            && _behaviour.WantsIdleGesture(FrameDelta))
        {
            _animator.PlayIdleGesture((int)_brain.CurrentPersona, _brain.IdleTendency);

            // 动作刚开始播 → 立刻禁止移动，别让她带着这个姿态继续滑。
            if (_motion is not null && blockWhileMoving)
                _motion.Paused = true;
        }

        // 被甩开了（瞬移跟上）→ 立刻说一句抱怨，而不是等下一次闲聊计时。
        if (_npc.NeedsTeleport && !_wasTeleported)
            _brain?.NoticeTeleported();

        _wasTeleported = _npc.NeedsTeleport;

        // 情境反应：看她对玩家在做的事有没有反应（战斗 / 劳作 / 久站 / 落后）。
        // ⚠️ 用 _wasTeleported 判"落后"：它在 NoticeTeleported 之后才被更新，
        // 这里读到的正是"这一帧刚发生了瞬移"，正是我们要的语义。
        // 放在最后，因为它依赖本帧算出的距离、行为状态与瞬移标记。
        if (_brain is not null && _behaviour is not null && !_afk.Active)
        {
            // 她正在说话时保持当前情境不变，否则一句台词会被判成"情境变了"而打断。
            var lastScene = _brain.CurrentScene;

            var scene = _behaviour.PlayerInCombat   ? NpcBrain.Scene.战斗
                      : _behaviour.PlayerIsCrafting  ? NpcBrain.Scene.劳作
                      : _wasTeleported               ? NpcBrain.Scene.落后
                      : _brain.IsSpeaking             ? lastScene
                      : _behaviour.StateElapsed > 30f ? NpcBrain.Scene.久站
                      :                                NpcBrain.Scene.平静;

            _brain.CurrentScene = scene;

            if (_config?.SceneReactions ?? true)
                _brain.UpdateSceneReaction(scene, FrameDelta);
        }

        // ── v0.18.50：天气 / 时段 / 战斗 / 互动 的台词触发 ──
        // 放在情境反应之后：那边是"大情境"，这边是"具体事件"，
        // 两边共用 NpcBrain 的说话通道，谁先谁后只影响同一帧里谁抢到嘴。
        // ⚠️ 挂机模式下全部静默（v0.18.69.21）——她坐着休息，一句话都不说。
        if (!_afk.Active)
        {
            UpdateEnvironmentLines();
            UpdateJobLines();
            UpdateCombatAndTouchLines(here, playerPos, playerRotation, playerDist);
            UpdatePlayerEmoteReaction();
        }

        // v0.18.53 说话开合：她此刻在不在说话由 NpcBrain 说了算，
        // 动画层只在**口型值真的变了**时才调游戏那个入口（绝不每帧写）。
        _animator?.UpdateLipSync(_brain?.IsSpeaking ?? false, FrameDelta);

        _brain?.Update(_npc, playerPos, FrameDelta);
    }

    // ── v0.18.50 台词触发器 ────────────────────────────────────────
    //
    // 控制器只做一件事：**判定发生了什么**；"这句话该怎么说"全在 NpcBrain / NpcLines。
    // 每个触发器都是「沿 + 冷却」：只在状态翻转的那一帧开口，绝不会每帧都判成新事件。

    private Core.NpcLines.Weather  _seenWeather = Core.NpcLines.Weather.未知;
    private Core.NpcLines.DayPhase _seenPhase  = Core.NpcLines.DayPhase.白天;
    private bool  _envPrimed;
    private bool  _wasInCombat;
    private float _combatChatTimer;
    private float _lastHpPercent = 1f;
    private bool  _hasHp;
    private float _gazeHold;
    private float _closeHold;

    // ── v0.18.51 职业切换 ──
    private uint  _lastJobId;      // 上次开口时玩家是哪个职业（ClassJob 行号）
    private bool  _jobPrimed;      // false = 还没记过"当前职业"，首次只记不说
    private float _jobCheckTimer;  // 不必每帧查表，0.4 秒看一次
    private string _lastJobName = string.Empty;

    /// <summary>换区 / 重新召唤时把触发器的记忆清掉。</summary>
    private void ResetLineTriggers()
    {
        _envPrimed        = false;
        _wasInCombat      = false;
        _combatChatTimer  = 0f;
        _hasHp            = false;
        _lastHpPercent    = 1f;
        _gazeHold        = 0f;
        _closeHold        = 0f;

        // 职业记忆也一起清：换区后重新"认一次"当前职业，不该立刻冒一句。
        _jobPrimed     = false;
        _jobCheckTimer = 0f;
        _lastJobId     = 0;
        _lastJobName   = string.Empty;
    }

    /// <summary>
    /// 玩家换了职业 → 说一句跟那个职业有关的话（v0.18.51）。
    ///
    /// <para>⚠️ <b>触发纪律</b>（用户明确要求）：切换后只触发一次，
    /// 下一次开口必须是切到了<b>与目前不同</b>的职业。
    /// 所以这里比的是职业 id：<c>jobId == _lastJobId</c> 直接返回 —— 一句都不说。</para>
    /// </summary>
    private void UpdateJobLines()
    {
        if (_brain is null)
            return;

        // 不用每帧查表：换职业最快也要几秒，0.4 秒看一次绰绰有余。
        _jobCheckTimer -= FrameDelta;
        if (_jobCheckTimer > 0f)
            return;
        _jobCheckTimer = 0.4f;

        uint jobId;
        string jobName;

        try
        {
            // ⚠️ 用 Dalamud 的<b>托管属性</b>，不去猜 Character+0x?? 的偏移（v0.18.42 的 C0000005 教训）。
            // ⚠️ 而且它不是 byte —— 这个版本的 ICharacter.ClassJob 是 **RowRef<ClassJob>**，
            // 行号在 .RowId、名字在 .Value.Name，省得自己再查一遍表。
            var player = _objectTable?.LocalPlayer;
            if (player is null)
                return;

            var row   = player.ClassJob;
            jobId     = row.RowId;
            jobName   = JobNameOf(row);
        }
        catch
        {
            return;
        }

        // 0 = 还没进角色 / 读不出来。别把它当成"换职业了"。
        if (jobId == 0)
            return;

        // 第一次只记不说：刚进游戏就知道你是骑士，不该张口就来一句。
        //
        // ⚠️ v0.18.52：**她不在场时也照记**（只更新记忆、不开口）。
        // 旧版把整个检查放在"她必须在场"的分支里，于是你趁她不在时换职业、
        // 再把她叫出来，她会拿"旧职业→新职业"补一句 —— 那句话你已经听不到了，很怪。
        // 现在任何时候都同步记忆，只有她确实在身边时才真的说。
        if (!_jobPrimed)
        {
            _jobPrimed   = true;
            _lastJobId   = jobId;
            _lastJobName = jobName;
            return;
        }

        if (jobId == _lastJobId)
            return;

        var changed = _lastJobId != 0;      // 从"未知"恢复过来不算换职业
        _lastJobId   = jobId;
        _lastJobName = jobName;

        if (!changed || !(_config?.JobLines ?? true))
            return;

        if (_npc is null || !_npc.IsAlive)
            return;                          // 她不在场：只记账，不开口

        // v0.18.52：名字解析有三层兜底（职业名 → 职能 → 行号表），
        // 全都落空才用最普通的"换了吗"那句。详情见 NpcJobLines.ResolveJob。
        var job = Core.NpcJobLines.ResolveJob(jobId, jobName);

        var pool = Core.NpcJobLines.Lines(_brain.CurrentPersona, job)
                ?? Core.NpcJobLines.RoleLines(_brain.CurrentPersona, Core.NpcJobLines.RoleOf(job))
                ?? Core.NpcJobLines.GenericLines(_brain.CurrentPersona);

        if (Core.NpcJobLines.LastResolved.Length > 0)
            LogJobResolved(jobId, job);

        _brain.OnJob(job, pool);
    }

    /// <summary>
    /// 把"行号 → 职业名"的解析结果写进诊断（v0.18.52）。
    ///
    /// <para>用户反馈"生产采集类总是触发无指向的通用句"，说明名字没对上。
    /// 与其猜，不如<b>每次换职业都把行号和解析出来的名字记下来</b>，
    /// 一眼就能看出是表里的 key 写错了，还是客户端返回的名字不一样。</para>
    /// </summary>
    private void LogJobResolved(uint jobId, string resolved)
    {
        var note = string.Concat("[SmartNpc] 职业切换: 行号=", jobId.ToString(),
                                 " Lumina名=\"", _lastJobName, "\" 解析为=\"", resolved,
                                 "\" 来源=", Core.NpcJobLines.LastResolved);

        _log.Information(note);
        Diag?.Append(note);
    }

    // ── v0.18.53：玩家对她做表情动作 → 她有反应 ────────────────────

    private ushort _lastPlayerEmoteId;
    private float  _emoteProbeTimer;

    /// <summary>玩家上一次对她做的动作（诊断显示用）。</summary>
    public string LastPlayerEmote { get; private set; } = string.Empty;

    /// <summary>
    /// 每 0.15 秒探一次玩家是不是新起了一个表情动作，并且<b>当前目标是她</b>。
    ///
    /// <para>⚠️ <b>必须选中她</b>（用户原话："一定要选中她时"）：玩家没选中她就做动作，
    /// 一句都不说 —— 那不是对她说，她凭什么接话。</para>
    /// </summary>
    private void UpdatePlayerEmoteReaction()
    {
        if (_brain is null)
            return;

        _emoteProbeTimer    -= FrameDelta;

        if (_emoteProbeTimer > 0f)
            return;

        _emoteProbeTimer = 0.15f;

        if (_npc is not { IsAlive: true })
            return;

        if (!(_config?.EmoteReactions ?? true))
            return;

        var player = _objectTable?.LocalPlayer;
        if (player is null || player.Address == nint.Zero)
            return;

        ushort emoteId;

        try
        {
            // Character +0x630 EmoteController，其中 +0x14 = EmoteId（dnfile 实锤）。
            emoteId = ((Character*)player.Address)->EmoteController.EmoteId;
        }
        catch
        {
            return;
        }

        // 同一个动作不算"又做了一次"；动作收尾（归 0）也不算。
        if (emoteId == 0 || emoteId == _lastPlayerEmoteId)
        {
            _lastPlayerEmoteId = emoteId;
            return;
        }

        _lastPlayerEmoteId = emoteId;

        if (!IsPlayerTargetingHer())
            return;

        var name = NpcAnimator.EmoteNames.TryGetValue(emoteId, out var n) ? n : string.Empty;

        // v0.18.69.11：忽略名单（/pose「改变姿势」等）—— 不是对她做的互动，
        // 不说话、不比划、不占冷却。放在归类之前，防止台词窜台。
        if (Core.NpcEmoteReactions.IsIgnored(name))
            return;

        // v0.18.69.9：台词归类走 KindFor（覆盖表先行）—— 与回应动作共用同一套逐动作语义，
        // 否则会出现"她敬礼却说'递毛巾'"的错位。
        var kind = Core.NpcEmoteReactions.KindFor(name);

        var pool = Core.NpcEmoteReactions.Lines(_brain.CurrentPersona, kind)
                ?? Core.NpcEmoteReactions.Lines(_brain.CurrentPersona, NpcLines.React.通用);

        if (!_brain.OnEmote(name, pool))
            return;

        LastPlayerEmote = name.Length > 0 ? name : "#" + emoteId;

        // v0.18.62：回应走**语义映射表**（用户否决"一律镜像"）—— 每个动作都要有
        // "合适"的回应：军礼回军礼、跳舞回拍手、亲昵回害羞、攻击回害怕、声援回加油……
        // 没有专属对应时兜底点头（绝不做"她也做同一个动作"的盲镜像）。
        var respName = Core.NpcEmoteReactions.ResponseEmoteNameFor(name);
        var respRow  = _animator?.FindEmoteRow(respName) ?? 0;

        var respOk = respRow != 0
                     && _animator is not null
                     && _animator.PlayResponseEmote(respRow, _animator.EmoteLoopTimelineOf(respRow));

        // 兜底：管线回应没成（行不支持等）→ 走旧的动作通路比划一下。
        if (!respOk)
        {
            var resolved = _animator?.ResolveActionName(Core.NpcEmoteReactions.GestureFor(kind));
            if (resolved is not null && _animator is not null)
                _animator.Play(resolved, Core.NpcGesture.DurationFor(resolved));

            respRow = 0;
        }

        var note = string.Concat("[SmartNpc] 玩家对 NPC 做动作: 行号=", emoteId.ToString(),
                                 " 名=\"", LastPlayerEmote, "\" 归类=", kind,
                                 " 回应PlayEmote=", respRow != 0 ? respRow.ToString() : "（走旧动作通路）");
        _log.Information(note);
        Diag?.Append(note);
    }

    /// <summary>
    /// 玩家的<b>硬目标</b>是不是她。
    ///
    /// <para>走 <c>TargetSystem.Instance()->Target</c>（+0x80，dnfile 实锤字段名 <c>Target</c>），
    /// 直接跟她的地址比 —— 比 EntityId 更直接，不怕对象表索引那一层出岔子。</para>
    ///
    /// <para>⚠️ 取不到 TargetSystem / 她不在场 → <b>false</b>：宁可不说，也不要乱接话。</para>
    /// </summary>
    private bool IsPlayerTargetingHer()
    {
        if (_npc is not { IsAlive: true })
            return false;

        try
        {
            var ts = FFXIVClientStructs.FFXIV.Client.Game.Control.TargetSystem.Instance();
            if (ts is null)
                return false;

            var hard = ts->Target;
            return hard is not null && (nint)hard == _npc.Address;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>动作名清单只落一次盘（每次召唤都写一遍没必要）。</summary>
    private static bool _actionsDumped;

    /// <summary>
    /// 把 Emote 表里<b>所有</b>真实动作名写成 <c>actions.txt</c>（v0.18.52）。
    ///
    /// <para>为什么要这一份：语义动作匹配（<see cref="Core.NpcGesture"/>）只能拿
    /// "表里真的存在"的名字去配。用户点名要用「手抚胸 / 飞吻 / 表达爱意 / 激励 /
    /// 表情：微笑」这几个，我得先确认客户端里的名字<b>一字不差</b>是什么 ——
    /// 猜错了不会崩，只会导致这条规则<b>永远匹配不上</b>（退化成只说话），
    /// 这种"静默失效"最难查。所以落一份全表，一眼就能对。</para>
    ///
    /// <para>只写一次，写失败就算了（不影响任何功能）。</para>
    /// </summary>
    private void DumpActionNames()
    {
        if (_actionsDumped || Diag is null)
            return;

        _actionsDumped = true;

        try
        {
            var names = _animator?.AvailableActions;
            if (names is null || names.Count == 0)
                return;

            var body = new System.Text.StringBuilder();
            body.Append("SmartNpc 动作表（Emote 表真实名字，共 ").Append(names.Count).AppendLine(" 个）");
            body.AppendLine("写入时间=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            body.AppendLine(new string('-', 60));

            foreach (var n in names)
                body.AppendLine(n);

            System.IO.File.WriteAllText(
                System.IO.Path.Combine(Diag.DirectoryPath, "actions.txt"),
                body.ToString(),
                new System.Text.UTF8Encoding(false));

            // 用户点名的那几个到底在不在表里 —— 直接标出来。
            var wanted = new[] { "手抚胸", "害羞", "飞吻", "表达爱意", "激励", "表情：微笑", "表情：幸福", "表情：担心" };
            var found = new System.Text.StringBuilder("[SmartNpc] 动作核对：");

            foreach (var w in wanted)
            {
                var hit = string.Empty;

                foreach (var n in names)
                {
                    if (n.Contains(w, StringComparison.Ordinal))
                    {
                        hit = n;
                        break;
                    }
                }

                found.Append(w).Append(hit.Length > 0 ? "=有(" + hit + ")" : "=无").Append("  ");
            }

            Diag.Append(found.ToString());
        }
        catch
        {
            // 落盘失败无所谓
        }
    }

    /// <summary>从 <c>RowRef&lt;ClassJob&gt;</c> 里取职业名（取不到返回空串，由兜底台词接手）。</summary>
    private static string JobNameOf(Lumina.Excel.RowRef<Lumina.Excel.Sheets.ClassJob> row)
    {
        try
        {
            var s = row.Value.Name.ToString();
            return s ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>游戏内天气 / 时段变化 → 说一句。</summary>
    private void UpdateEnvironmentLines()
    {
        // 取样已经在 OnFrameworkUpdate 最前面跑过了（她不在场时也要跑），
        // 这里只负责"变了没有 → 要不要开口"。
        if (_brain is null)
            return;

        var weather = Core.NpcEnvironment.Weather;
        var phase   = Core.NpcEnvironment.Phase;

        // 第一次只记不说话：刚进游戏就读到一个天气，不该张口就来一句"下雨了"。
        if (!_envPrimed)
        {
            _envPrimed   = true;
            _seenWeather = weather;
            _seenPhase   = phase;
            return;
        }

        if (weather != _seenWeather)
        {
            _seenWeather = weather;

            // 特殊天气（副本异象等）：默认只记不开口 —— 在没有雨的副本里喊"下雨了"很出戏。
            // 打开了 SpecialWeatherLines 才沿用那个名词说一句。
            var special   = weather is Core.NpcLines.Weather.其他 or Core.NpcLines.Weather.未知;
            var allowKind = !special || (_config?.SpecialWeatherLines ?? false);

            if (allowKind && (_config?.WeatherLines ?? true))
            {
                // v0.18.51：优先说**带真实天气名词**的那句（"今天真是碧空如洗呢~！"）。
                // 名词取不到时才退回按晴/雨/雪归类的关心台词。
                var noun = Core.NpcEnvironment.WeatherNoun;

                var said = (_config?.WeatherNameLines ?? true)
                        && !string.IsNullOrWhiteSpace(noun)
                        && _brain.OnWeatherName(noun);

                if (!said && !special)
                    _brain.OnWeather(weather);
            }
        }

        if (phase != _seenPhase)
        {
            _seenPhase = phase;

            if (_config?.DayPhaseLines ?? true)
                _brain.OnDayPhase(phase);
        }
    }

    /// <summary>
    /// 战斗阶段（进入 / 交战中 / 受击 / 胜利 / 撤退）+ 玩家互动（选中 / 注视 / 靠近）。
    /// </summary>
    private void UpdateCombatAndTouchLines(Vector3 here, Vector3 playerPos, float playerRotation, float playerDist)
    {
        if (_brain is null || _behaviour is null || _npc is null)
            return;

        var player = _objectTable?.LocalPlayer;
        if (player is null)
            return;

        var dt = FrameDelta;

        // ── 血量 ──────────────────────────────────────────────
        var maxHp     = Math.Max(1u, player.MaxHp);
        var hpPercent = Math.Clamp((float)player.CurrentHp / maxHp, 0f, 1f);

        if (!_hasHp)
        {
            _hasHp         = true;
            _lastHpPercent = hpPercent;
        }

        var drop = _lastHpPercent - hpPercent;

        // ── 战斗阶段 ──────────────────────────────────────────
        var inCombat    = _behaviour.PlayerInCombat;
        var combatLines = _config?.CombatLines ?? true;

        if (inCombat && !_wasInCombat)
        {
            if (combatLines)
                _brain.OnCombat(Core.NpcLines.Combat.进入);

            _combatChatTimer = 9f;   // 进战斗先安静一会儿，别和开场白撞车
        }
        else if (!inCombat && _wasInCombat)
        {
            // 脱战：血量难看算"撤退"，还算健康就是"胜利"。
            if (combatLines)
                _brain.OnCombat(hpPercent < 0.5f
                    ? Core.NpcLines.Combat.撤退
                    : Core.NpcLines.Combat.胜利);
        }
        else if (inCombat)
        {
            _combatChatTimer -= dt;
            if (_combatChatTimer <= 0f)
            {
                _combatChatTimer = 14f;

                if (combatLines)
                {
                    // v0.18.51：原来的「暴击 / 直击专属夸赞」检测不到（要 hook ActionEffect 包，
                    // 成本高且易随版本失效），按用户裁决**直接并入普通战斗触发** ——
                    // 交战期间一半说助威、一半说夸赞。
                    _brain.OnCombat(Random.Shared.Next(2) == 0
                        ? Core.NpcLines.Combat.攻击
                        : Core.NpcLines.Combat.称赞);
                }
            }
        }

        _wasInCombat = inCombat;

        // ── 掉血 → 关心 ────────────────────────────────────────
        // 一次掉 12% 以上才算"挨了一下"，否则小怪蹭一下就会一直念。
        if (drop >= 0.12f && (_config?.TouchLines ?? true))
            _brain.OnTouch(Core.NpcLines.Touch.受伤关心, 25f);

        _lastHpPercent = hpPercent;

        // ── 玩家把她选成目标 ───────────────────────────────────
        var targeted = Plugin.TargetManager is { } tm
                    && tm.Target is { } t
                    && t.Address == _npc.Address;

        _brain.UpdateSelection(targeted, _config?.TouchLines ?? true);

        // ── 玩家在看她 / 贴得很近 ──────────────────────────────
        //
        // 「被注视」= 玩家**面朝**她、距离适中、而且站住了（转身路过的不算）。
        // 她平时跟在身后，所以你要真的回头看她，才会触发——这正是我们要的语义。
        var toNpcYaw = MathF.Atan2(here.X - playerPos.X, here.Z - playerPos.Z);
        var facing   = MathF.Abs(NormalizeAngle(toNpcYaw - playerRotation)) < 0.6f;   // ±35°
        var still    = _playerGait.RawSpeed < 0.25f;
        var inRange  = playerDist is > 0.6f and < 8f;

        if (facing && still && inRange)
            _gazeHold += dt;
        else
            _gazeHold = 0f;

        // v0.18.51：贴近距离改为可自定义（配置 CloseTouchDistance，默认 2 米）。
        var closeDist = Math.Clamp(_config?.CloseTouchDistance ?? 2f, 0.05f, 8f);

        if (still && playerDist < closeDist)
            _closeHold += dt;
        else
            _closeHold = 0f;

        // 两个都满足时优先说"被靠近"（那是更明确的互动），并且**一帧只说一句**。
        if (_closeHold > 3f)
        {
            _closeHold = 0f;
            _gazeHold = 0f;

            if (_config?.TouchLines ?? true)
                _brain.OnTouch(Core.NpcLines.Touch.被靠近, 60f);
        }
        else if (_gazeHold > 4f)
        {
            _gazeHold = 0f;

            if (_config?.TouchLines ?? true)
                _brain.OnTouch(Core.NpcLines.Touch.被注视, 45f);
        }
    }

    /// <summary>把角度差折到 -π ~ +π。</summary>
    private static float NormalizeAngle(float a)
    {
        while (a > MathF.PI)  a -= 2f * MathF.PI;
        while (a < -MathF.PI) a += 2f * MathF.PI;
        return a;
    }

    /// <summary>
    /// 站定时把"允许看向镜头"打开，让她的头 / 视线跟着你（第三人称下镜头就在你背后）。
    /// </summary>
    // ── v0.16.2：头 / 眼超转幅时的二选一状态 ──
    // 0=没超转幅  1=放弃追踪  2=转身追（身体转，带左右转身动作）
    private int   _overflowMode;
    private float _overflowTimer;
    private int   _overflowDir;   // 超转幅时该往哪边转（+1 / -1）

    // ──「始终注视玩家」关闭时的占视状态（#2）──
    // 占比与时长全部面板可调（Configuration.GazeLookPercent / GazeLookMin/Max /
    // GazeAwayMin/Max，v0.18.34），整段保持再重掷（见 ApplyHeadLook 内注释）。
    private bool  _gazeOn    = true;    // 当前是否处于"在看你"的时段
    private float _gazeTimer;           // 本时段剩余秒数（≤0 = 该重掷了）

    /// <summary>是否已经进入"转身追"且还没转完 —— 用于迟滞，避免半途掐掉转身动画。</summary>
    private bool  _turningActive;
    private float _turningTimeout;  // 转身剩余超时（秒），兜底防死循环
    private float _lastDelta;       // 最近一帧与目标的角度差（诊断用）
    private bool  _wasActionBusy;   // 上一帧是否在做动作（检测动作结束的下降沿）
    private int   _turnTraceTail;   // 转身结束后再追记多少帧（诊断用）

    /// <summary>逐帧流水文件：只在转身期间（及结束后若干帧）写，用来抓"动作断在哪个帧"。</summary>
    private static readonly string TurnTracePath = System.IO.Path.Combine(
        System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData),
        "XIVLauncherCN", "pluginConfigs", "SmartNpc", "turn-trace.txt");

    private void TraceTurn()
    {
        try
        {
            var bo     = _animator?.ActualBaseOverride ?? 0;
            var moving = _motion?.IsMoving ?? false;
            var speed  = _motion?.CurrentSpeed ?? 0f;
            var busy   = _animator?.IsBusy ?? false;

            System.IO.File.AppendAllText(TurnTracePath,
                string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "{0:HH:mm:ss.fff} delta={1:F3} active={2} mode={3} left={4:F2} BO={5} moving={6} speed={7:F2} busy={8} walking={9} turning={10}",
                    System.DateTime.Now, _lastDelta, _turningActive, _overflowMode,
                    _turningTimeout, bo, moving, speed, busy,
                    _animator?.IsWalking ?? false, _animator?.IsTurning ?? false)
                + System.Environment.NewLine,
                new System.Text.UTF8Encoding(false));
        }
        catch
        {
            // 诊断写入绝不能影响插件本身
        }
    }
    private static readonly Random OverflowRng = new();

    /// <summary>平移取证流水文件（v0.18.18）：点亮结束后 5 秒，逐帧记录三个位置。</summary>
    private static readonly string SlideTracePath = System.IO.Path.Combine(
        System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData),
        "XIVLauncherCN", "pluginConfigs", "SmartNpc", "slide-trace.txt");

    /// <summary>
    /// 平移取证的一帧（v0.18.18）。三列位置各司其职：
    /// <b>L</b>=逻辑位置（GameObject.Position，我们每帧写的那个）；
    /// <b>D</b>=绘制对象位置（CharacterBase.Position，画面上实际显示的）；
    /// <b>P</b>=玩家位置。L 不动而 D 在滑 = 游戏插值在作怪；L 自己在动 = 移动层在作怪。
    /// </summary>
    private void TraceSlideFrame(int frameIndex)
    {
        try
        {
            if (frameIndex == 1)
            {
                System.IO.File.WriteAllText(SlideTracePath,
                    string.Format("── 点亮结束 {0:HH:mm:ss.fff}（站稳窗口 {1:0.0}s，之后允许移动）──\n",
                        System.DateTime.Now, SettleSeconds),
                    new System.Text.UTF8Encoding(false));
            }

            if (_npc is null || _npc.Address == nint.Zero)
                return;

            var lp = ((GameObject*)_npc.Address)->Position;

            var dp = "D=（无绘制对象）";
            var draw = NpcFactory.GetDrawObject(_npc);
            if (draw is not null)
            {
                var p = draw->Position;
                dp = string.Format("D=({0:F2},{1:F2},{2:F2})", p.X, p.Y, p.Z);
            }

            var player = _objectTable?.LocalPlayer;
            var pp     = player is null ? System.Numerics.Vector3.Zero : player.Position;

            // v0.18.20：动画状态取证 —— "站笔直滑行"到底是不是 sequencer 空转。
            // play=false + spd>0 = 她在位移但 sequencer 里没有任何在播的时间轴。
            var tlWalk  = _animator?.WalkTimeline ?? 0;
            var tlRun   = _animator?.RunTimeline ?? 0;
            var bo      = _animator?.ActualBaseOverride ?? 0;
            var mode    = _animator?.ActualMode;
            var gait    = _motion?.CurrentGait.ToString() ?? "?";
            var want    = _animator?.WrittenBase ?? 0;
            var stuck   = _animator?.AnimationConfirmed ?? false;

            System.IO.File.AppendAllText(SlideTracePath,
                string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "{0:HH:mm:ss.fff} f={1} L=({2:F2},{3:F2},{4:F2}) {5} P=({6:F2},{7:F2},{8:F2}) settle={9} animWait={10:F2} spd={11:F2} gait={12} tl={13}/{14} want={15} base={16} stuck={17} mode={18}\n",
                    System.DateTime.Now, frameIndex,
                    lp.X, lp.Y, lp.Z, dp,
                    pp.X, pp.Y, pp.Z,
                    _settleTimer > 0f ? 1 : 0,
                    _animWait,
                    _motion?.CurrentSpeed ?? 0f,
                    gait, tlWalk, tlRun, want, bo, stuck ? 1 : 0, mode),
                new System.Text.UTF8Encoding(false));
        }
        catch
        {
            // 诊断写入绝不能影响插件本身
        }
    }


    private void ApplyHeadLook(float playerDist, Vector3 playerPos, uint playerEntityId)
    {
        if (_npc is null || _npc.Address == nint.Zero)
            return;

        var character = (Character*)_npc.Address;
        var go        = (GameObject*)_npc.Address;

        if (_motion?.Actor is { Selected: true } actor)
        {
            if (!actor.Ready) return;
            if (actor.LookAtPlayer && playerEntityId != 0) SetHeadTarget(character, playerEntityId);
            else ClearHeadTarget(character);
            return;
        }

        // 呼唤到达时由 NPC 选中玩家，停留结束后恢复原有的自动注视规则。
        // 传送当帧的 playerDist 仍是移动前的距离，因此先处理到达状态。
        if (_motion is { Socializing: true } talking)
        {
            if (talking.SocialTarget != 0) SetHeadTarget(character, talking.SocialTarget);
            else ClearHeadTarget(character);
            return;
        }
        var facingCaller = _motion?.FacingCaller == true;
        if (facingCaller || (_config?.NeverGazeAtPlayer ?? false))
        {
            if (facingCaller && playerEntityId is not (0 or 0xE0000000))
                SetHeadTarget(character, playerEntityId);
            else
                ClearHeadTarget(character);
            _overflowMode   = 0;
            _overflowTimer  = 0f;
            _turningActive  = false;
            _turningTimeout = 0f;
            _gazeOn         = true;
            _gazeTimer      = 0f;
            return;
        }

        // ── v0.18.32 注视模式仲裁（用户最终裁定，优先级从高到低）──
        // ①「始终不注视玩家」 → 完全不看（方法开头已处理）；
        // ②「站定时用头/视线看」= **纯移动闸门，不再覆盖频率**：
        //      勾选 = 怎么看交给③决定，但一走起来视线立刻收回、头回正目视前方；
        //      不勾 = 怎么看同样交给③决定，站定/行动都照③执行；
        // ③「始终注视玩家」= 注视频率（两种闸门状态下都生效）：
        //      勾选 = 一直看着你；不勾 = 自然张望：占比/时长面板可调
        //     （默认约 60% 时间看你，10~20 秒；约 40% 移开，5~10 秒）。
        // ⚠️ 占视状态必须**整段保持数秒**，绝不能逐帧重掷 —— 否则她的头会在
        // "看你/看别处"之间高频抖动（和转身追"决定必须保持住"是同一个教训）。
        // ⚠️ 与超转幅的「转身追 / 干脆不看」二选一互不干涉：视线移开的时段
        // 直接跳过整段追踪逻辑（她此刻是**故意不看**，不该触发转身追）。
        var standing     = !(_motion?.IsMoving ?? false);
        var standingGate = _config?.CameraHeadLook ?? true;

        // ② 移动闸门：勾「站定时看」时，走动一律收回视线
        if (standingGate && !standing)
        {
            ClearHeadTarget(character);
            _overflowMode   = 0;
            _overflowTimer  = 0f;
            _turningActive  = false;
            _turningTimeout = 0f;
            _gazeOn         = true;   // 占视状态复位：下次进来默认"在看你"
            _gazeTimer      = 0f;
            return;
        }

        // 距离闸门（所有注视模式共用）
        if (playerDist > Core.MotionTuning.HeadLookMaxDistance || playerEntityId == 0)
        {
            ClearHeadTarget(character);
            _overflowMode  = 0;
            _overflowTimer = 0f;
            _gazeOn        = true;
            _gazeTimer     = 0f;
            return;
        }

        // ③ 注视频率（v0.18.32：不再被②覆盖，始终生效）：
        //    「始终注视玩家」勾 = 一直看；不勾 = 40% 占视周期。
        if (!(_config?.AlwaysGazeAtPlayer ?? true))
        {
            _gazeTimer -= FrameDelta;
            if (_gazeTimer <= 0f)
            {
                // 占比与时长全部面板可调（v0.18.34）
                var lookPct  = Math.Clamp(_config?.GazeLookPercent ?? 60f, 0f, 100f);
                var lookMin  = MathF.Max(0.5f, _config?.GazeLookMin ?? 10f);
                var lookMax  = MathF.Max(lookMin,  _config?.GazeLookMax ?? 20f);
                var awayMin  = MathF.Max(0.5f, _config?.GazeAwayMin ?? 5f);
                var awayMax  = MathF.Max(awayMin,  _config?.GazeAwayMax ?? 10f);

                if (OverflowRng.Next(100) < lookPct)
                {
                    _gazeOn    = true;                                    // 注视 lookMin~lookMax 秒
                    _gazeTimer = lookMin + (float)OverflowRng.NextDouble() * (lookMax - lookMin);
                }
                else
                {
                    _gazeOn    = false;                                   // 移开视线 awayMin~awayMax 秒
                    _gazeTimer = awayMin + (float)OverflowRng.NextDouble() * (awayMax - awayMin);
                }
            }

            if (!_gazeOn)
            {
                ClearHeadTarget(character);
                _overflowMode   = 0;
                _overflowTimer  = 0f;
                _turningActive  = false;   // 故意不看 → 进行中的转身也一并收掉
                _turningTimeout = 0f;
                return;
            }
        }

        // 她当前的朝向，与"要看向玩家"的朝向，差多少
        var toPlayer = MathF.Atan2(playerPos.X - go->Position.X, playerPos.Z - go->Position.Z);
        var delta    = Core.NpcMotion.NormalizeAngle(toPlayer - go->Rotation);
        _lastDelta   = delta;   // 诊断用

        var absDelta = MathF.Abs(delta);

        // 头/眼转幅：面板可调（度 → 弧度）
        var headTurnLimit = MathF.Max(0.1f, (_config?.HeadTurnLimitDeg ?? 66f) * MathF.PI / 180f);

        // ⚠️ v0.18.31：**移动中绝不转身追**。
        // 行动时身体面朝前进方向（移动层管），头/眼够得着就追、够不着就收回 ——
        // 边走边触发转身动画/身体转向会与 locomotion 打架（用户要的"行动时一直看"
        // 指头/眼视线，不是把整个人拧过去）。
        if (!standing)
        {
            if (absDelta <= headTurnLimit)
                SetHeadTarget(character, playerEntityId);
            else
                ClearHeadTarget(character);

            _overflowMode  = 0;
            _overflowTimer = 0f;
            return;
        }

        if (!_turningActive)
        {
            if (absDelta <= headTurnLimit)
            {
                // 头 / 眼够得着：交给游戏引擎自己追踪（AnamCore.SetHeadTarget）
                SetHeadTarget(character, playerEntityId);
                _overflowMode  = 0;
                _overflowTimer = 0f;
                return;
            }

            // ── 超出头/眼转幅 ──
            // 随机二选一：① 放弃追踪 ② 真的转身体（带转身动作）。
            // ⚠️ 决定必须**保持住**：每帧重掷会让她在两种行为之间抖。
            if (_overflowTimer <= 0f)
            {
                // 面板可调的"转身追 vs 干脆不看"比例（%，默认 80）
                var turnChance = Math.Clamp(_config?.TurnChancePercent ?? 80f, 0f, 100f);
                _overflowMode  = OverflowRng.Next(100) < turnChance ? 2 : 1;
                _overflowTimer = Core.MotionTuning.HeadOverflowHoldSeconds;
                _overflowDir   = delta > 0f ? 1 : -1;
            }

            _overflowTimer -= FrameDelta;

            if (_overflowMode == 2)
            {
                _turningActive  = true;
                _turningTimeout = Core.MotionTuning.TurnMaxSeconds;
            }
        }
        else
        {
            // ⚠️ 已经在转身：**一直转到真的对上为止**（迟滞）。
            // 不能再用 HeadTurnLimit 判结束 —— 那会在还剩几十度时把转身动画掐掉，
            // 剩下那一小段变成没有动画的干转（用户反馈"微小转向时容易平移"就是它）。
            _overflowMode = 2;
            _overflowDir  = delta > 0f ? 1 : -1;

            _turningTimeout -= FrameDelta;

            // 双保险：转到位 或 超时，任一满足即结束。
            // 超时兜底是为了防止"永远对不上"导致转身动画无限循环。
            if (absDelta < Core.MotionTuning.TurnDoneThreshold || _turningTimeout <= 0f)
            {
                _turningActive  = false;
                _overflowMode   = 0;
                _overflowTimer  = 0f;
                _turningTimeout = 0f;
            }
        }

        if (_overflowMode == 1)
            ClearHeadTarget(character);                 // ① 放弃追踪
        else
            SetHeadTarget(character, playerEntityId);   // ② 转身追
    }

    /// <summary>照 AnamCore.SetHeadTarget：设 TargetId，游戏引擎自动做头 / 眼追踪。</summary>
    private static void SetHeadTarget(Character* character, uint entityId)
    {
        character->TargetId.ObjectId = entityId;
        character->TargetId.Type     = 0;
    }

    /// <summary>照 AnamCore.ClearHeadTarget：置 0xE0000000，头 / 眼回正。</summary>
    private static void ClearHeadTarget(Character* character)
    {
        character->TargetId.ObjectId = 0xE0000000;
        character->TargetId.Type     = 0;
    }

    public void Dispose()
    {
        // 同步销毁：见 Plugin.Dispose 的注释（IFramework 是插件作用域的）。
        if (_framework is not null)
            _framework.Update -= OnFrameworkUpdate;

        _slappy?.Withdraw();
        // v0.18.69.22：副 NPC 全部送走。
        SubNpcs?.Dispose();
        SubNpcs = null;

        if (_npc is { } handle && handle.IsAlive)
        {
            // 销毁前把"看向镜头"收回来，别给游戏留一个改过的标志位。
            if (handle.Address != nint.Zero)
                ((Character*)handle.Address)->LookAt.IsFacingCamera = false;

            NpcFactory.Despawn(handle);
        }

        _npc = null;
    }
}
