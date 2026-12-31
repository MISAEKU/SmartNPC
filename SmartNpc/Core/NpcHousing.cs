using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using NativeObjectKind = FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind;

using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Group;

namespace SmartNpc.Core;

/// <summary>
/// 住宅家具/庭具障碍层（v0.18.17 引入，v0.18.18 加固 + 落盘诊断）。
///
/// <para>优先使用游戏实体。没有可查询碰撞的物件才退回绘制包围盒或半径估算。</para>
///
/// <para><b>v0.18.18 加固（第一版实测无效后的三个疑点全部堵上）：</b>
/// ① 逐对象 try/catch —— 旧版整表一个 try，对象表里一格坏的整个扫描就放弃；
/// ② HitboxRadius ≤ 0 的家具给兜底半径 0.7（旧版直接丢弃 = 全部漏掉）；
/// ③ 扫描结果落盘 <c>housing-trace.txt</c>（2s 节流）—— 各类型对象计数 + 家具圆样本，
///    "家具到底收没收到、半径多大、类型对不对" 一眼可查，不再盲猜。</para>
///
/// <para><b>v0.18.19（第二轮实测 circles=0，trace 只留最后一次扫描且没记全类型）：</b>
/// ① trace 改<b>追加式</b>（带行数上限裁剪），并记录 24m 内<b>全类型对象普查</b>
///    + 最近的非玩家对象样本 —— 家具在对象表里到底是什么类型，下一轮数据直接给答案；
/// ② 普通交互物只按真实场景射线处理。住宅管理器仍可独立提供家具。</para>
///
/// <para><b>已知取舍：</b>没有可信包围盒时按圆估计家具范围。</para>
/// </summary>
internal static unsafe class NpcHousing
{
    private struct Obstacle
    {
        public Vector3 Pos;
        public float   Radius;
        public uint    SubKind;
        public string  Name;

        // 仅为没有可查询实体的物件保留几何估算。
        public Vector3 Min;
        public Vector3 Max;
        public float   TopY;
        public bool    Walkable;
        public bool    HasBounds;
    }

    /// <summary>当前生效的家具圆。双缓冲：扫描成功才整体替换。</summary>
    // ⚠️ 不能 readonly：扫描用元组交换整体替换缓冲（readonly 字段禁止赋值）。
    private static List<Obstacle> Obstacles = new(64);
    private static List<Obstacle> Scanning = new(64);

    private static int _nativeCount;
    private static float _scanCooldown;
    private static float _traceCooldown;
    private static int   _lastCircleCount = -1;   // -1 = 尚未扫描过，首轮必写
    private static int   _traceLines;

    /// <summary>
    /// 扫描节流（秒）。
    /// ⚠️ v0.18.24：0.5 → 0.25 —— "走过"标也在扫描期打，扫得越勤她对
    /// 玩家路径的反应越快（用户点名"扫描也要灵敏"）。家具不会自己动，
    /// 变的是"玩家踩过哪些圆"，0.25s 跟手且开销可忽略（~300 条目查表）。
    /// </summary>
    private const float ScanInterval = 0.25f;

    /// <summary>诊断落盘节流（秒）。</summary>
    private const float TraceInterval = 2f;

    /// <summary>扫描半径（米）。瞬移兜底默认 14 + 出生偏移，24 覆盖她所有可能去的落点。</summary>
    private const float ScanRadius = 24f;

    /// <summary>HitboxRadius 无效（≤0）时的兜底半径（米）。</summary>
    private const float FallbackRadius = 0.7f;

    /// <summary>家具圆半径上限（米）。异常大的读数钳住，免得半个房间都是障碍。</summary>
    private const float MaxRadius = 5f;

    /// <summary>顶面比家具落点高不到这个数 = 就在地面上，不算"可站上台面"。</summary>
    private const float WalkableTopMin = 0.05f;

    /// <summary>
    /// 顶面比家具落点高出多少以内才算"可以站上去"（米）。
    /// 桥面/平台/桌面在这个范围；书柜/墙体/大树的上沿远超它 —— 那种东西
    /// 顶上能站也不该走上去穿模，继续当障碍。
    /// </summary>
    private const float WalkableTopMax = 1.6f;

    /// <summary>垂直容差（米）。楼上楼下的家具不算障碍。</summary>
    private const float VerticalTolerance = 4f;

    /// <summary>
    /// 单个扫描周期最多收录多少个家具圆。
    /// ⚠️ v0.18.24：96 → 192 —— v0.18.23 室内实测 circles=96/96 打满
    ///（HousingManager 接通后一个房间就有 200+ 件），打满 = 后面的家具漏收。
    /// </summary>
    private const int MaxObstacles = 192;

    /// <summary>换区 / 送走她时清空（旧地图的家具在新地图上不存在）。</summary>
    public static void Reset()
    {
        Active = false;
        Outdoor = false;
        _nativeCount = 0;
        Obstacles.Clear();
        Scanning.Clear();
        _scanCooldown = 0f;
    }

    /// <summary>
    /// 每帧调用（内部 0.25s 节流）。center 用<b>玩家</b>位置 ——
    /// 出生点/瞬移落点都围绕玩家，扫描圈以玩家为心才能提前覆盖落点。
    /// </summary>
    public static void Tick(float deltaTime, IObjectTable? objectTable, Vector3 center, nint selfAddress)
    {
        _scanCooldown -= deltaTime;
        if (_scanCooldown <= 0f)
        {
            _scanCooldown = ScanInterval;
            Scan(objectTable, center, selfAddress);

            // ⚠️ v0.18.19：家具圆数量一变化就立刻落盘 —— 上一轮的 trace 是覆盖写，
            // 用户"测家具那一下"的数据被后续空地心跳冲掉了，等于没测。
            if (Obstacles.Count != _lastCircleCount)
            {
                _lastCircleCount = Obstacles.Count;
                WriteTrace(center);
            }
        }

        _traceCooldown -= deltaTime;
        if (_traceCooldown <= 0f)
        {
            _traceCooldown = TraceInterval;
            WriteTrace(center);
        }
    }

    internal static bool Active { get; private set; }
    // GetFurnitureManager 在住宅区道路和室内都可用。只在明确加载室外区域时
    // 收窄身体碰撞层，换区中或无法确定时保留室内门墙检测。
    internal static bool Outdoor { get; private set; }

    private static void UpdateArea(bool outdoor, bool indoor, bool hasFurnitureData)
    {
        // 区域先于家具列表可用时，室内也要检测门和地板。换区时两个指针
        // 可能同时存在，只有明确在室外才排除道路上的辅助碰撞。
        Active = outdoor || indoor || hasFurnitureData;
        Outdoor = outdoor && !indoor;
    }

    private static void Scan(IObjectTable? objectTable, Vector3 center, nint selfAddress)
    {
        if (objectTable is null)
            return;

        Scanning.Clear();
        KindCounts.Clear();
        NearSamples.Clear();
        BoxSamples.Clear();
        SeenAddresses.Clear();
        HousingSeenCount = 0;
        _nativeCount = 0;

        var length = 0;
        try { length = objectTable.Length; } catch { return; }

        for (var i = 0; i < length; i++)
        {
            // ⚠️ v0.18.18：逐对象 try —— 对象表任何一格读取出错都不能拖垮整个扫描。
            // 旧版整表一个 try，一格坏 = 全盘放弃 = 缓存永远空 = 照样穿模。
            nint address;
            byte kind;
            Vector3 pos;
            float rawRadius;
            uint subKind;
            string name = "";
            try
            {
                var obj = objectTable[i];
                if (obj is null)
                    continue;

                address = obj.Address;
                if (address == nint.Zero || address == selfAddress)
                    continue;

                var go = (GameObject*)address;
                kind   = (byte)go->ObjectKind;
                pos    = new Vector3(go->Position.X, go->Position.Y, go->Position.Z);
                rawRadius = go->HitboxRadius;
                subKind   = go->SubKind;
                name      = ReadName(address);
            }
            catch
            {
                continue;
            }

            // ⚠️ v0.18.23：过滤与收录逻辑移入 AddObstacle（HousingManager 来源共用）。
            AddObstacle(address, kind, pos, rawRadius, subKind, name, center, fromObjectTable: true);
        }

        // ── v0.18.23：真正的家具/庭具在 HousingManager（对象表里根本没有）──
        //
        // v0.18.22 的名字落盘一锤定音：对象表 24m 内只有「传唤铃/简易以太之光/
        // 市场布告板」三个固定设施（EventObj），用户摆的庭具桥/平台一件都不在 ——
        // 住宅摆放物不注册进 Framework 对象表，由 HousingManager 自管：
        //   HousingManager.Instance()->GetFurnitureManager()->ObjectManager
        //     ->ObjectArray._objects[i]（室外 200 / 室内 600 槽）。
        // 每个条目 HousingObject 直接继承 GameObject（Position/HitboxRadius/
        // DrawObject 全在标准偏移，CS 源码 [Inherits<GameObject>] 确认）——
        // 当 GameObject* 用，现有半径/包围盒/可站立顶面逻辑全部直接生效，
        // 而且这批对象**真的有 DrawObject**，v0.18.20 的顶面方案这才真正跑得起来。
        var outdoor = false;
        var indoor = false;
        try
        {
            var hm = HousingManager.Instance();
            if (hm is not null)
            {
                outdoor = hm->OutdoorTerritory != null;
                indoor = hm->IndoorTerritory != null;
                var fm = hm->GetFurnitureManager();
                if (fm is not null)
                {
                    var arr = &fm->ObjectManager.ObjectArray;
                    var capacity = Math.Min((int)arr->ObjectCount, 640);
                    var objs = arr->Objects;   // Pointer<GameObject>*（_objects 的公开访问器）
                    var housingSeen = 0;
                    for (var i = 0; i < capacity; i++)
                    {
                        GameObject* entry;
                        try { entry = objs[i].Value; }
                        catch { continue; }
                        if (entry is null)
                            continue;
                        housingSeen++;
                        if (!SeenAddresses.Add((nint)entry))
                            continue;

                        var hkind = (byte)entry->ObjectKind;
                        var hpos  = entry->Position;
                        if (!float.IsFinite(hpos.X) || !float.IsFinite(hpos.Y) || !float.IsFinite(hpos.Z))
                            continue;

                        // 住宅数组里只会有住宅对象 —— 不过 kind 过滤，直接收。
                        AddObstacle((nint)entry, hkind, hpos, entry->HitboxRadius,
                                    entry->SubKind, ReadName((nint)entry), center,
                                    fromObjectTable: false);
                    }
                    HousingSeenCount = housingSeen;
                }
                else
                {
                    HousingSeenCount = -1;   // manager 在但家具管理器没加载
                }
            }
            else
            {
                HousingSeenCount = -1;
            }
        }
        catch
        {
            // 不在住宅区 / 结构没加载：对象表路径照旧，绝不能拖垮扫描
            HousingSeenCount = -1;
        }

        // 双缓冲交换：只整体替换，绝不清空旧缓存再慢慢填（中间帧会全裸奔）。
        // 空房间也需要住宅地板层。普通场景的事件触发器不能开启该层。
        UpdateArea(outdoor, indoor, HousingSeenCount >= 0 || _nativeCount != 0 || Scanning.Count != 0);
        (Obstacles, Scanning) = (Scanning, Obstacles);

        // ⚠️ 计数变量不能叫 walkable —— 上面的 for 循环体（子作用域）里已经用过这个名字，
        // C# 会因"子作用域与外层重名"直接报 CS0136。
        var walkCount = 0;
        foreach (var o in Obstacles)
            if (o.Walkable)
                walkCount++;
        WalkableCount = walkCount;

        // ⚠️ v0.18.28：Walked 标（玩家实测缓存派生）随脚印路线一起退役 ——
        // 玩家走过的地方不再豁免障碍圆，障碍判定回归纯几何。
    }

    /// <summary>本轮扫描去重（对象表与 HousingManager 可能撞同一个地址）。</summary>
    private static readonly HashSet<nint> SeenAddresses = new(128);

    /// <summary>本轮从 HousingManager 数组里看到的条目数（-1 = 不可用）。诊断用。</summary>
    public static int HousingSeenCount { get; private set; }

    // 家具可能由多层组合构成。只在扫描周期内访问已激活的布局部件，不保存原生指针。
    private static bool HasMovementSurface(SharedGroupLayoutInstance* group, int depth, ref int budget)
    {
        if (group == null || depth >= 8 || budget <= 0) return false;
        var parts = group->Instances.Instances;
        var count = parts.LongCount;
        if (count <= 0 || count > 4096) return false;
        for (var i = 0; i < count && budget > 0; i++)
        {
            budget--;
            var node = parts[i].Value;
            if (node == null || node->Instance == null) continue;
            var part = node->Instance;
            switch (part->Id.Type)
            {
                case InstanceType.SharedGroup:
                    if (HasMovementSurface((SharedGroupLayoutInstance*)part, depth + 1, ref budget))
                        return true;
                    break;
                case InstanceType.BgPart:
                case InstanceType.CollisionBox:
                    if (!part->IsActive || !part->IsColliderLoaded() || !part->IsColliderActive()) continue;
                    var shape = part->GetCollider();
                    if (shape != null && shape->Scene != null && (shape->VisibilityFlags & 1) != 0
                        && (shape->LayerMask & NpcCollisionWorld.Movement) != 0)
                        return true;
                    break;
            }
        }
        return false;
    }

    /// <summary>
    /// 把一个候选对象收进障碍表（对象表 / HousingManager 两个来源共用）。
    /// 返回 false = 被 kind/垂直/距离/容量过滤。
    /// </summary>
    private static bool AddObstacle(nint address, byte kind, Vector3 pos, float rawRadius,
                                    uint subKind, string name, Vector3 center, bool fromObjectTable)
    {
        // 门的可交互模型在开启后仍可能存在。单凭绘制包围盒不能判断通道是否封闭。
        if (fromObjectTable && kind != (byte)NativeObjectKind.HousingEventObject)
            return false;

        // 垂直方向差太远 = 楼上楼下，不算。
        if (MathF.Abs(pos.Y - center.Y) > VerticalTolerance)
            return false;

        var dx = pos.X - center.X;
        var dz = pos.Z - center.Z;
        var distSq = dx * dx + dz * dz;
        if (distSq > ScanRadius * ScanRadius)
            return false;

        // ── 普查记账：全类型计数 + 就近样本 ──
        CensusKind(kind);
        RecordNearSample(kind, subKind, rawRadius, pos, distSq, name);

        // 床头、扶手、桥栏会把整个绘制盒抬高。已有移动层实体时，脚底和
        // 身体都按同一套原生射线判断，不再叠加包围盒或估算圆。
        try
        {
            var budget = 256;
            if (HasMovementSurface(((GameObject*)address)->SharedGroupLayoutInstance, 0, ref budget))
            {
                SeenAddresses.Add(address);
                _nativeCount++;
                return true;
            }
        }
        catch
        {
            // 区域切换期间布局可能还没就绪，保留原有兜底。
        }
        // ⚠️ 半径 ≤0 不再丢弃 —— 部分家具的 HitboxRadius 可能没填，
        // 丢弃 = 该漏的还是漏。给兜底半径，宁可多绕半步也不穿模。
        var r = rawRadius;
        if (!float.IsFinite(r) || r <= 0f)
            r = FallbackRadius;
        r = Math.Clamp(r, 0.2f, MaxRadius);

        // ── 可站立顶面：读世界包围盒 ──
        // ComputeAxisAlignedBounds 返回世界空间 AABB（DrawObject 自带世界位移/旋转），
        // Max.Y 就是"能站的那个面"的高度。签名 (AxisAlignedBounds*) -> AxisAlignedBounds*：
        // 参数是输出缓冲区，必须给真实内存再取地址传入（v0.18.21 的教训）。
        var hasBounds = false;
        var bMin      = Vector3.Zero;
        var bMax      = Vector3.Zero;
        var walkable  = false;
        var hasDraw   = false;
        try
        {
            var drawObj = ((GameObject*)address)->DrawObject;
            if (drawObj != null)
            {
                hasDraw = true;
                FFXIVClientStructs.FFXIV.Common.Math.AxisAlignedBounds buf;
                var bp = drawObj->ComputeAxisAlignedBounds(&buf);
                if (bp != null)
                {
                    var bMinY = bp->Min.Y;
                    var bMaxY = bp->Max.Y;
                    // 水平碰撞与顶面共用同一份世界包围盒。坏坐标不能生成无限平台。
                    if (bp->Min.X < bp->Max.X && bMinY < bMaxY && bp->Min.Z < bp->Max.Z
                        && MathF.Abs(bp->Min.X - pos.X) < 30f && MathF.Abs(bp->Max.X - pos.X) < 30f
                        && MathF.Abs(bMinY - pos.Y) < 30f && MathF.Abs(bMaxY - pos.Y) < 30f
                        && MathF.Abs(bp->Min.Z - pos.Z) < 30f && MathF.Abs(bp->Max.Z - pos.Z) < 30f)
                    {
                        bMin      = bp->Min;
                        bMax      = bp->Max;
                        hasBounds = true;
                        var rise  = bMaxY - pos.Y;
                        walkable  = rise > WalkableTopMin && rise <= WalkableTopMax;
                    }
                }
            }
        }
        catch
        {
            // 包围盒读不到就退回纯障碍：绝不能影响扫描本身
        }

        if (Scanning.Count >= MaxObstacles)
            return false;
        SeenAddresses.Add(address);

        Scanning.Add(new Obstacle
        {
            Pos = pos, Radius = r, SubKind = subKind, Name = name,
            Min = bMin, Max = bMax, TopY = hasBounds ? bMax.Y : pos.Y,
            Walkable = walkable, HasBounds = hasBounds,
        });
        RecordBoxSample(kind, pos, name, hasDraw, hasBounds, bMin.Y, bMax.Y);
        return true;
    }

    /// <summary>
    /// 水平线段 <paramref name="from"/> → <paramref name="from"/> + <paramref name="unit"/> × <paramref name="dist"/>
    /// 返回进入家具包围盒或估算圆的最近距离（<see cref="float.MaxValue"/> = 通畅）。
    ///
    /// <para><paramref name="selfRadius"/> 为零时按射线实际高度检测，正值表示从脚底检查整个人。
    /// 保留已重叠时离开家具的路径。</para>
    /// </summary>
    public static float SegmentHit(Vector3 from, Vector3 unit, float dist, float selfRadius)
        => TraceSegment(from, unit, dist, selfRadius, null);

    // 返回脚底高度的阻挡区间。估算圆沿用脚踝至肩部的高度，站位、扫掠和
    // 松手退让共用同一判断。可信包围盒还要排除可以走上去的顶面。
    private static (float Low, float High) BlockedFloors(in Obstacle item)
    {
        if (!item.HasBounds) return (item.Pos.Y - .05f - 1.6f, item.Pos.Y + 2.1f - .16f);
        var high = item.Max.Y - .08f;
        if (item.Walkable)
            high = MathF.Min(high, MathF.BitDecrement(item.TopY - PirtenHandoff.AvoidancePlanner.StepLimit));
        return (item.Min.Y - 1.73f, high);
    }

    // 仅在已与无碰撞盒的估算圆重叠时退让。不能把附近其它家具一并过滤。
    private static bool Overlaps(Obstacle item, Vector3 feet)
    {
        if (item.HasBounds || !AtBodyHeight(item, feet.Y))
            return false;
        var dx = feet.X - item.Pos.X;
        var dz = feet.Z - item.Pos.Z;
        var radius = item.Radius + NpcDetour.BodyRadius;
        // 与 BlocksBody 的接触判定一致，恰好相切时也允许朝外退出。
        return dx * dx + dz * dz <= radius * radius;
    }

    internal static bool FindOverlap(Vector3 feet, out Vector3 away, out Vector3 tangent)
    {
        away = tangent = Vector3.Zero;
        var found = false;
        foreach (var item in Obstacles)
        {
            if (!Overlaps(item, feet)) continue;
            found = true;
            var offset = new Vector3(feet.X - item.Pos.X, 0, feet.Z - item.Pos.Z);
            away += offset;
            // 对向重叠时合力可能为零。保留一条实际圆周切线，优先取离圆心较远、
            // 法向更稳定的接触。两个方向都必须逐个复核所有重叠圆。
            if (offset.LengthSquared() > tangent.LengthSquared())
                tangent = new(-offset.Z, 0, offset.X);
        }
        return found;
    }

    internal static bool LeavesOverlaps(Vector3 feet, Vector3 next)
    {
        foreach (var item in Obstacles)
        {
            if (!Overlaps(item, feet)) continue;
            // 整条线段与每个重叠圆心的距离只增不减，不能从圆内穿向对面。
            var offset = new Vector3(feet.X - item.Pos.X, 0, feet.Z - item.Pos.Z);
            var delta = new Vector3(next.X - feet.X, 0, next.Z - feet.Z);
            var dot = Vector3.Dot(offset, delta);
            if (dot >= 0) continue;
            // 远离地图原点时相切位移会舍入。用整段最近点复核，仅容许
            // 0.1 mm 的坐标误差，且落点必须比起点离圆心更远。
            if ((offset + delta).LengthSquared() <= offset.LengthSquared()) return false;
            var nearest = offset + delta * Math.Min(1, -dot / delta.LengthSquared());
            if (nearest.Length() + .0001f < offset.Length()) return false;
        }
        return true;
    }

    private static bool AtBodyHeight(in Obstacle item, float floor)
    {
        var (low, high) = BlockedFloors(item);
        return floor >= low && floor <= high;
    }

    private static Vector3 BoxOffset(in Obstacle item, Vector3 feet)
        => new(feet.X - Math.Clamp(feet.X, item.Min.X, item.Max.X), 0,
               feet.Z - Math.Clamp(feet.Z, item.Min.Z, item.Max.Z));

    // 薄板已压肩时，腰部射线可能完全碰不到板。取最近受阻圆上的真实法线。
    internal static Vector3 BoxEscape(Vector3 feet, float radius)
    {
        var away = Vector3.Zero;
        foreach (var item in Obstacles)
        {
            if (!item.HasBounds || !AtBodyHeight(item, feet.Y)) continue;
            var offset = BoxOffset(item, feet);
            if (offset.LengthSquared() <= radius * radius) away += offset;
        }
        return away;
    }

    // 可信包围盒对整段身体做连续检测，防止薄横板落在腰线和头部射线之间。
    // 低台阶由地面采样决定能否踏上，估算圆仍沿用同层和退让规则。
    internal static bool BlocksBody(Vector3 start, Vector3 dir, float length, float radius,
        Vector3? leaving, float rise = 0)
        => BlocksSweep(start, dir, length, radius, leaving, rise, false, out _);

    internal static bool BlocksSweep(Vector3 start, Vector3 dir, float length, float radius,
        Vector3? leaving, float rise, bool separating, out Vector3 obstruction)
    {
        // 常规行走只要知道这一步是否被挡。贴墙退让还需要从起点指向首次
        // 接触点的水平向量，供运动层求切线。不能用终点或家具的扫描顺序代替。
        obstruction = Vector3.Zero;
        var end = start + dir * length;
        float slope = length > 0 ? rise / length : 0;
        float nearest = float.PositiveInfinity;
        float first, last, entry;
        foreach (var item in Obstacles)
        {
            // 只检查身体与物体在高度上相交的那段路。坡底到坡顶取整段
            // 最高点会把已走出横板范围后的抬升也算进去，反向下坡同理。
            var (low, high) = BlockedFloors(item);
            first = 0;
            last = MathF.Min(length, nearest);
            if (low > high || !Clip(start.Y, slope, low, high, ref first, ref last)) continue;
            entry = float.PositiveInfinity;
            if (!item.HasBounds)
            {
                if (leaving is { } feet && Overlaps(item, feet)) continue;
                TestDisk(item.Pos.X, item.Pos.Z, radius + item.Radius);
                if (entry < nearest)
                {
                    if (!separating) return true;
                    nearest = entry;
                    var centre = dir * entry;
                    var offset = new Vector3(item.Pos.X - start.X, 0, item.Pos.Z - start.Z) - centre;
                    var gap = offset.Length();
                    obstruction = gap > item.Radius ? centre + offset * (1 - item.Radius / gap) : centre;
                }
                continue;
            }
            var min = item.Min;
            var max = item.Max;
            if (Math.Max(start.X, end.X) < min.X - radius || Math.Min(start.X, end.X) > max.X + radius ||
                Math.Max(start.Z, end.Z) < min.Z - radius || Math.Min(start.Z, end.Z) > max.Z + radius) continue;

            // 圆盘扫过矩形等价于中心线穿过圆角扩张盒。两条矩形带覆盖直边，
            // 四个角单独算最近点，避免把斜向擦过柜角的通道误封为方角。
            if (length == 0 || (separating && first == 0))
            {
                var offset = BoxOffset(item, start);
                if (offset.LengthSquared() <= radius * radius)
                {
                    // 起点已压到这一件家具时，整步只能沿切线或远离它。
                    // 对凸盒，朝向外法线一侧的线段到盒子的距离不会减小。
                    if (separating && Vector3.Dot(offset, dir) >= 0) continue;
                    obstruction = -offset;
                    return true;
                }
                if (length == 0) continue;
            }
            TestStrip(min, max, radius, 0);
            TestStrip(min, max, 0, radius);
            if (!separating && entry <= last) return true;
            TestDisk(min.X, min.Z, radius);
            TestDisk(min.X, max.Z, radius);
            TestDisk(max.X, min.Z, radius);
            TestDisk(max.X, max.Z, radius);
            if (entry >= nearest) continue;
            if (!separating) return true;
            nearest = entry;
            // 在局部坐标内取盒上最近点，地图坐标较大时保留亚毫米精度。
            obstruction = new(Math.Clamp(dir.X * entry, min.X - start.X, max.X - start.X), 0,
                              Math.Clamp(dir.Z * entry, min.Z - start.Z, max.Z - start.Z));
        }
        return float.IsFinite(nearest);

        void TestStrip(Vector3 min, Vector3 max, float dx, float dz)
        {
            float enter = first, exit = last;
            if (Clip(start.X, dir.X, min.X - dx, max.X + dx, ref enter, ref exit)
                && Clip(start.Z, dir.Z, min.Z - dz, max.Z + dz, ref enter, ref exit))
                entry = MathF.Min(entry, enter);
        }

        void TestDisk(float x, float z, float r)
        {
            if (entry == first) return;
            var dx = x - start.X;
            var dz = z - start.Z;
            var projection = dx * dir.X + dz * dir.Z;
            var t = Math.Clamp(projection, first, last);
            var nearX = dx - dir.X * t;
            var nearZ = dz - dir.Z * t;
            if (nearX * nearX + nearZ * nearZ > r * r) return;
            if (!separating || first == last) { entry = first; return; }
            // 单位方向投影减去半弦长即入圆时刻。若横板在上坡途中才碰到
            // 肩部，入圆时刻必须截到实际发生垂直重叠的区间内。
            var side = dx * dir.Z - dz * dir.X;
            var half = MathF.Sqrt(MathF.Max(0, r * r - side * side));
            entry = MathF.Min(entry, Math.Clamp(projection - half, first, last));
        }
    }

    internal static float TraceSegment(Vector3 from, Vector3 unit, float dist, float selfRadius,
        Vector3? leaving, bool includeEstimated = true)
    {
        var best = float.MaxValue;
        if (Obstacles.Count == 0 || dist <= 0f)
            return best;

        var len = MathF.Sqrt(unit.X * unit.X + unit.Z * unit.Z);
        if (len < 0.0001f)
            return best;

        var ux = unit.X / len;
        var uz = unit.Z / len;
        var high = from.Y + (selfRadius > 0 ? 1.7f : 0);

        foreach (var o in Obstacles)
        {
            if (o.HasBounds)
            {
                if (high < o.Min.Y || from.Y > o.Max.Y) continue;
                // 旧放置检查按脚底传入身体半宽。步行扫掠按实际射线高度传入零，
                // 由规划器结合命中点前后的地面区分低台阶与栏杆。
                if (selfRadius > 0 && o.Walkable && PirtenHandoff.AvoidancePlanner.WithinStep(from.Y, o.TopY))
                    continue;
                if (from.X > o.Min.X && from.X < o.Max.X && from.Z > o.Min.Z && from.Z < o.Max.Z)
                    continue;

                // 长柜、桥面两端可远在交互半径以外。直接裁剪线段，避免用估算圆截短实体。
                float entry = 0, exit = dist;
                if (Clip(from.X, ux, o.Min.X - selfRadius, o.Max.X + selfRadius, ref entry, ref exit)
                    && Clip(from.Z, uz, o.Min.Z - selfRadius, o.Max.Z + selfRadius, ref entry, ref exit)
                    && exit > 0)
                    best = MathF.Min(best, entry);
                continue;
            }
            // 无绘制模型时的估算圆也必须区分楼层，不能封住正上方和下方的路。
            if (!includeEstimated || (leaving is { } feet && Overlaps(o, feet))) continue;
            if (from.Y > o.Pos.Y + 2.1f || high < o.Pos.Y - .05f)
                continue;

            var ox = o.Pos.X - from.X;
            var oz = o.Pos.Z - from.Z;

            var t = ox * ux + oz * uz;
            var rr = o.Radius + selfRadius;
            if (t < -rr || t > dist + rr) continue;
            var side = ox * uz - oz * ux;
            var chord = rr * rr - side * side;
            if (chord < 0) continue;
            var half = MathF.Sqrt(chord);
            var enter = t - half;
            var leave = MathF.Min(dist, t + half);
            var inside = ox * ox + oz * oz <= o.Radius * o.Radius;
            if (!inside && leave >= 0 && enter <= leave)
                best = MathF.Min(best, MathF.Max(0, enter));
        }

        return best;
    }

    private static bool Clip(float start, float dir, float min, float max, ref float enter, ref float leave)
    {
        if (MathF.Abs(dir) < 1e-7f) return start >= min && start <= max;
        var a = (min - start) / dir;
        var b = (max - start) / dir;
        enter = MathF.Max(enter, MathF.Min(a, b));
        leave = MathF.Min(leave, MathF.Max(a, b));
        return enter <= leave;
    }

    /// <summary>诊断用：当前缓存了多少个家具圆。</summary>
    public static int ObstacleCount => Obstacles.Count;

    /// <summary>诊断用：其中有多少个是"可站立"的（顶面接管生效的）。</summary>
    public static int WalkableCount { get; private set; }

    /// <summary>
    /// 读对象名（v0.18.22，诊断落盘用）。
    /// <c>GameObject._name</b> 在 +0x030，Fixed 64 字节 NUL 结尾 —— 偏移取自本机
    /// FFXIVClientStructs 元数据 dump，不走任何可能不存在的虚函数。
    /// </summary>
    private static unsafe string ReadName(nint address)
    {
        try
        {
            var p = (byte*)(address + 0x30);
            var len = 0;
            while (len < 64 && p[len] != 0)
                len++;
            return len == 0 ? "" : System.Text.Encoding.UTF8.GetString(p, len);
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// (x, z) 水平落点若站在某件<b>可站立</b>家具的正上方，返回那件家具的顶面高度；
    /// 否则返回 NaN（v0.18.20）。
    ///
    /// <para><paramref name="refY"/> 是她此刻的参考高度（射线打到的地形）：
    /// 只接受与参考高度差 ≤3.5 米的顶面 —— 楼上/头顶的架子不该把楼下的人吸上去。</para>
    ///
    /// <para>只采纳世界包围盒内、且不高于本次向下探测上限的顶面。</para>
    /// </summary>
    public static float TopSurfaceAt(float x, float z, float refY, float ceiling = float.PositiveInfinity)
    {
        var best = float.NaN;
        foreach (var o in Obstacles)
        {
            if (!o.Walkable || !o.HasBounds)
                continue;

            if (x < o.Min.X || x > o.Max.X
                || z < o.Min.Z || z > o.Max.Z)
                continue;

            if (o.TopY > ceiling || MathF.Abs(o.TopY - refY) > 3.5f)
                continue;

            if (float.IsNaN(best) || o.TopY > best)
                best = o.TopY;
        }

        return best;
    }

    // ── 落盘诊断（v0.18.18 引入，v0.18.19 重写为追加式 + 全类型普查）──
    //
    // 第一轮的教训：trace 是覆盖写、只留最后一次扫描，用户"测家具那一下"的数据
    // 被后续空地心跳冲掉了；而且没记"周围还有什么类型的对象"，circles=0 分不清
    // 是"没家具"还是"家具不叫这个名字"。现在：
    //   · 追加写 + 行数上限裁剪 —— 历史不丢；
    //   · 24m 内全类型对象计数（kinds{}）—— 家具挂着什么类型一目了然；
    //   · 最近的非玩家对象样本（near[...]）—— 类型/SubKind/半径/位置齐全。

    private static readonly Dictionary<int, int> KindCounts = new();

    private struct NearSampleInfo
    {
        public byte    Kind;
        public uint    SubKind;
        public float   Radius;
        public Vector3 Pos;
        public float   DistSq;
        public string  Name;
    }

    private static readonly List<NearSampleInfo> NearSamples = new(16);

    /// <summary>包围盒原始读数样本（v0.18.21）：诊断专用，只在 trace 里用。</summary>
    private struct BoxSampleInfo
    {
        public byte    Kind;
        public float   PosY;
        public bool    HasDraw;
        public bool    HasBounds;
        public float   MinY;
        public float   MaxY;
        public string  Name;
    }

    private static readonly List<BoxSampleInfo> BoxSamples = new(16);

    private static void RecordBoxSample(byte kind, Vector3 pos, string name, bool hasDraw, bool hasBounds,
                                        float minY, float maxY)
    {
        BoxSamples.Add(new BoxSampleInfo
        {
            Kind = kind, PosY = pos.Y, HasDraw = hasDraw, HasBounds = hasBounds,
            MinY = minY, MaxY = maxY, Name = name,
        });

        if (BoxSamples.Count > 24)
            BoxSamples.RemoveRange(0, BoxSamples.Count - 24);
    }

    private static void CensusKind(byte kind)
    {
        KindCounts.TryGetValue(kind, out var n);
        KindCounts[kind] = n + 1;
    }

    private static void RecordNearSample(byte kind, uint subKind, float radius, Vector3 pos, float distSq,
                                         string name)
    {
        NearSamples.Add(new NearSampleInfo
        {
            Kind = kind, SubKind = subKind, Radius = radius, Pos = pos, DistSq = distSq, Name = name,
        });

        // 只留最近的 16 个候选，扫完再裁。
        if (NearSamples.Count > 24)
        {
            NearSamples.Sort((a, b) => a.DistSq.CompareTo(b.DistSq));
            NearSamples.RemoveRange(16, NearSamples.Count - 16);
        }
    }

    private static void WriteTrace(Vector3 center)
    {
        try
        {
            var dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "XIVLauncherCN", "pluginConfigs", "SmartNpc");
            System.IO.Directory.CreateDirectory(dir);

            var sb = new System.Text.StringBuilder();
            sb.Append(string.Format("{0:HH:mm:ss} c=({1:F1},{2:F1},{3:F1}) circles={4}/{5} walk={6} housing={7}",
                DateTime.Now, center.X, center.Y, center.Z, Obstacles.Count, MaxObstacles,
                WalkableCount, HousingSeenCount));
            sb.Append($" native={_nativeCount}");

            // 全类型普查：kind:数量, ...
            var kinds = new List<int>(KindCounts.Keys);
            kinds.Sort();
            sb.Append(" kinds{");
            var first = true;
            foreach (var k in kinds)
            {
                if (!first) sb.Append(',');
                sb.Append(k).Append(':').Append(KindCounts[k]);
                first = false;
            }
            sb.Append('}');

            // 就近样本（最多 8 个，已按距离排序）。
            if (NearSamples.Count > 0)
            {
                NearSamples.Sort((a, b) => a.DistSq.CompareTo(b.DistSq));
                var n = Math.Min(NearSamples.Count, 8);
                sb.Append(" near[");
                for (var i = 0; i < n; i++)
                {
                    var s = NearSamples[i];
                    if (i > 0) sb.Append(" | ");
                    sb.Append($"k{s.Kind} r{(s.Radius > 0f ? s.Radius.ToString("F2") : "无")} "
                              + $"({s.Pos.X:F1},{s.Pos.Y:F1},{s.Pos.Z:F1})");
                    if (!string.IsNullOrEmpty(s.Name))
                        sb.Append("「").Append(s.Name.Length > 14 ? s.Name[..14] : s.Name).Append('」');
                }
                sb.Append(']');
            }

            // 可站立顶面清单（最多 6 个）：验证"桥/平台的顶面到底算到了多高"。
            var tops = new List<Obstacle>(8);
            foreach (var o in Obstacles)
                if (o.Walkable && o.HasBounds)
                    tops.Add(o);
            if (tops.Count > 0)
            {
                sb.Append(" tops[");
                for (var i = 0; i < Math.Min(tops.Count, 6); i++)
                {
                    var o = tops[i];
                    if (i > 0) sb.Append(" | ");
                    sb.Append($"top{o.TopY:F2} box({o.Min.X:F1},{o.Min.Z:F1})~({o.Max.X:F1},{o.Max.Z:F1})");
                }
                sb.Append(']');
            }

            // 包围盒原始读数（最多 10 件，带名字）：分得清"没绘制对象 / 返回空 / 高度门槛不对"。
            if (BoxSamples.Count > 0)
            {
                sb.Append(" boxes[");
                for (var i = 0; i < Math.Min(BoxSamples.Count, 10); i++)
                {
                    var s = BoxSamples[i];
                    if (i > 0) sb.Append(" | ");
                    sb.Append($"k{s.Kind} y{s.PosY:F1} draw{(s.HasDraw ? "Y" : "N")} "
                              + $"bb{(s.HasBounds ? $"{s.MinY:F2}~{s.MaxY:F2}" : "无")}");
                    if (!string.IsNullOrEmpty(s.Name))
                        sb.Append("「").Append(s.Name.Length > 12 ? s.Name[..12] : s.Name).Append('」');
                }
                sb.Append(']');
            }

            sb.Append('\n');
            var line = sb.ToString();

            var path = System.IO.Path.Combine(dir, "housing-trace.txt");

            // 追加写；超过 200 行裁到最近 60 行（防无限膨胀）。
            if (_traceLines >= 200)
            {
                var old = System.IO.File.ReadAllLines(path);
                var keep = Math.Min(old.Length, 60);
                var tail = new string[keep + 1];
                tail[0] = "……（前面已裁剪）……";
                Array.Copy(old, old.Length - keep, tail, 1, keep);
                System.IO.File.WriteAllLines(path, tail, new System.Text.UTF8Encoding(false));
                _traceLines = tail.Length;
            }

            System.IO.File.AppendAllText(path, line, new System.Text.UTF8Encoding(false));
            _traceLines++;
        }
        catch
        {
            // 诊断绝不影响主流程
        }
    }
}
