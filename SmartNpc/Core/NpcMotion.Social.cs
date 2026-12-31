using System.Numerics;
using PirtenHandoff;
using PirtenHandoff.Contracts;

namespace SmartNpc.Core;

public sealed unsafe partial class NpcMotion
{
    internal Vector3? SocialPoint { get; private set; }
    internal uint SocialTarget { get; private set; }
    internal bool Socializing => SocialPoint.HasValue && !Calling && !ExternallyMoved
        && !Actor.Selected && !Actor.Anchored;
    internal bool AvailableForSocial => !Calling && !ExternallyMoved && !Actor.Selected && !Actor.Anchored
        && !IsMoving && !IsJumping && !ObstaclePending && !_crossingGap && !_settlingFeet
        && _recoverTime <= 0f && !WaitingForExit && !CollisionFailed;

    internal void LookAtCompanion(Vector3? point, uint target = 0)
    {
        SocialPoint = point;
        SocialTarget = target;
    }

    internal bool CanSeeCompanion(Vector3 from, Vector3 to)
    {
        var distance = Vector3.Distance(from, to);
        if (!(distance > .01f) || !float.IsFinite(distance)) return false;
        var direction = (to - from) / distance;
        try
        {
            return _world.Raycast(from, direction, distance, CollisionLayer.Geometry) == null
                && _world.Raycast(from, direction, distance, CollisionLayer.Furniture) == null;
        }
        catch (CollisionUnavailableException) { return false; }
    }

    internal bool FacingCompanion(Vector3 current)
    {
        if (SocialPoint is not { } point || !Socializing || TurningInPlace) return false;
        var delta = point - current;
        return MathF.Abs(NormalizeAngle(MathF.Atan2(delta.X, delta.Z) - CurrentRotation)) < .18f;
    }
}
