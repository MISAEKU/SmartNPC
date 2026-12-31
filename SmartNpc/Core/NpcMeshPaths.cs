using System.Numerics;
using Dalamud.Plugin;
using PirtenHandoff;
using PirtenHandoff.Contracts;

namespace SmartNpc.Core;

/// <summary>可选的步行路点。仅在本地直路受阻时调用，不接管玩家移动。</summary>
internal sealed class NpcMeshPaths(IDalamudPluginInterface ipc, Func<uint> territory) : IPathProvider
{
    private long _checkAfter;
    private uint _zone;
    private Task<List<Vector3>>? _legacy;
    internal string? Source { get; private set; }

    public bool Ready
    {
        get
        {
            var now = Environment.TickCount64;
            var zone = territory();
            if (now < _checkAfter && zone == _zone) return Source != null;
            _zone = zone;
            _checkAfter = now + 2000;
            Source = null;
            if (zone == 0) return false;
            try
            {
                var mesh = ipc.GetIpcSubscriber<(uint Zone, bool Walk, bool Fly, bool Jump, bool Making, float Done)>(
                    "MappingTheRealm.GetMeshStatus");
                if (mesh.HasFunction && mesh.InvokeFunc() is { Walk: true } status && status.Zone == zone
                    && ipc.GetIpcSubscriber<Vector3, Vector3, bool, CancellationToken, Task<Vector3[]>>(
                        "MappingTheRealm.CalculatePath").HasFunction)
                    Source = "MTR";
            }
            catch (Exception) { /* 插件未加载或 IPC 版本不同。 */ }
            if (Source != null) return true;
            try
            {
                var ready = ipc.GetIpcSubscriber<bool>("vnavmesh.Nav.IsReady");
                if (ready.HasFunction && ready.InvokeFunc()
                    && ipc.GetIpcSubscriber<Vector3, Vector3, bool, Task<List<Vector3>>>("vnavmesh.Nav.Pathfind").HasFunction)
                    Source = "vnavmesh";
            }
            catch (Exception) { /* 两者都不可用时继续本地寻路。 */ }
            return Source != null;
        }
    }

    // 只有 NpcMotion 已确认被挡时才会向 PathFollower 请求中间点。
    public bool Clear(Vector3Dto from, Vector3Dto to) => false;

    public async Task<IReadOnlyList<Vector3Dto>> AskAsync(Vector3Dto from, Vector3Dto to, CancellationToken token)
    {
        IReadOnlyList<Vector3> points;
        if (Source == "MTR")
        {
            var path = ipc.GetIpcSubscriber<Vector3, Vector3, bool, CancellationToken, Task<Vector3[]>>(
                "MappingTheRealm.CalculatePath");
            points = await path.InvokeFunc(from.Vector(), to.Vector(), false, token).ConfigureAwait(false);
        }
        else if (Source == "vnavmesh" && _legacy is not { IsCompleted: false })
        {
            // 此接口没有取消参数。每个角色最多留一个未结束请求，丢弃过期结果。
            var path = ipc.GetIpcSubscriber<Vector3, Vector3, bool, Task<List<Vector3>>>("vnavmesh.Nav.Pathfind");
            _legacy = path.InvokeFunc(from.Vector(), to.Vector(), false);
            points = await _legacy.ConfigureAwait(false);
        }
        else return [];
        token.ThrowIfCancellationRequested();
        if (points is not { Count: > 0 and <= 4096 }
            || Vector3.DistanceSquared(points[^1], to.Vector()) > 2.25f) return [];
        return points.Select(p => p.Dto()).ToArray();
    }
}
