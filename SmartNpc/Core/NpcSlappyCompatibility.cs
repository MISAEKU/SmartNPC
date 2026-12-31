using System;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using SceneObjectType = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType;

namespace SmartNpc.Core;

/// <summary>
/// SmartNpc 与 SlappyGrabby 的兼容性快照。
/// Slappy 对非玩家角色的入口要求对象保持 BattleNpc/Pet，绘制对象是 Human，
/// 并且主骨架已经有可用的 Havok pose。仅仅把模型画成人还不足以进入它的控制通道。
/// </summary>
public readonly record struct NpcSlappyCompatibility(
    bool KindReady,
    bool HumanDrawReady,
    bool SkeletonReady,
    bool PoseReady,
    bool ModelInSync,
    int BoneCount,
    string Reason)
{
    public bool Ready => KindReady && HumanDrawReady && SkeletonReady && PoseReady && ModelInSync;

    public string Summary => Ready
        ? $"人形模型已同步（骨骼 {BoneCount}）"
        : $"模型未就绪 · {Reason}";

    public static NpcSlappyCompatibility Missing(string reason)
        => new(false, false, false, false, false, 0, reason);
}

/// <summary>与 SlappyGrabby 的人形宠物判定保持同一套读取顺序。</summary>
public static unsafe class NpcSlappyCompatibilityProbe
{
    public static NpcSlappyCompatibility Check(NpcHandle npc)
    {
        if (npc.Address == nint.Zero)
            return NpcSlappyCompatibility.Missing("对象无效");

        try
        {
            var go = (GameObject*)npc.Address;
            var kindReady = go->ObjectKind == ObjectKind.BattleNpc
                         && go->BattleNpcSubKind is BattleNpcSubKind.Pet or BattleNpcSubKind.Buddy;
            if (!kindReady)
                return new(kindReady, false, false, false, false, 0,
                    $"对象类型为 {go->ObjectKind}/{go->BattleNpcSubKind}");

            var draw = go->DrawObject;
            var humanDrawReady = draw is not null
                              && draw->Object.GetObjectType() == SceneObjectType.CharacterBase
                              && ((CharacterBase*)draw)->GetModelType() == CharacterBase.ModelType.Human;
            if (!humanDrawReady)
                return new(kindReady, false, false, false, false, 0, "绘制对象还不是 Human");

            var skeleton = ((CharacterBase*)draw)->Skeleton;
            var skeletonReady = skeleton is not null
                             && skeleton->PartialSkeletons is not null
                             && skeleton->PartialSkeletonCount >= 1;
            if (!skeletonReady)
                return new(kindReady, humanDrawReady, false, false, false, 0, "主骨架尚未生成");

            var pose = skeleton->PartialSkeletons[0].GetHavokPose(0);
            var poseReady = pose is not null && pose->Skeleton is not null;
            if (!poseReady)
                return new(kindReady, humanDrawReady, skeletonReady, false, false, 0, "Havok pose 尚未生成");

            var count = pose->Skeleton->Bones.Length;
            var modelInSync = pose->ModelInSync != 0 && count > 0 && count <= 4096;
            return new(kindReady, humanDrawReady, skeletonReady, true, modelInSync, count,
                modelInSync ? string.Empty : $"模型尚未同步（骨骼 {count}）");
        }
        catch (Exception ex)
        {
            return NpcSlappyCompatibility.Missing($"兼容性探针异常：{ex.Message}");
        }
    }
}
