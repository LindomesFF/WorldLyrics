namespace WorldLyrics.Rendering;

internal sealed class WorldAnchors
{
    private uint stageTerritory;
    private Vector3? stageCandidate;
    internal Vector3? StagePosition { get; private set; }
    internal bool CanLockStage => stageCandidate.HasValue;

    internal void UpdateStageContext(uint territoryId, Vector3? feet)
    {
        stageCandidate = territoryId != 0 && feet is { } p && float.IsFinite(p.LengthSquared()) ? p : null;
        if (territoryId != stageTerritory || territoryId == 0 || feet.HasValue && stageCandidate == null)
            ClearStage();
        stageTerritory = territoryId;
    }

    internal void LockStage() => StagePosition = stageCandidate;
    internal void ClearStage() => StagePosition = null;
    internal static Vector3 WithLensClearance(Vector3 center, in CameraFrame camera) => WorldScene.WithLensClearance(center, camera);
    internal static void Spring(ref Vector3 position, ref Vector3 velocity, Vector3 target, float damping, float dt) =>
        WorldScene.Spring(ref position, ref velocity, target, damping, dt);
}

internal sealed partial class WorldScene
{
    private uint stageTerritory;
    private Vector3? stageCandidate;
    private int ringSlot;
    internal Vector3? StagePosition { get; private set; }
    internal bool CanLockStage => stageCandidate.HasValue;

    internal void UpdateStageContext(uint territoryId, Vector3? feet)
    {
        stageCandidate = territoryId != 0 && feet is { } p && float.IsFinite(p.LengthSquared()) ? p : null;
        if (territoryId != stageTerritory || territoryId == 0 || feet.HasValue && stageCandidate == null)
        {
            ClearStage();
            Board.Reset();
        }
        stageTerritory = territoryId;
    }

    internal void LockStage() => StagePosition = stageCandidate;
    internal void ClearStage() => StagePosition = null;

    internal static Vector3 WithLensClearance(Vector3 center, in CameraFrame camera)
    {
        const float depthLimit = PerspectivePlane.Near + PerspectivePlane.FadeRange + 0.35f;
        float depth = camera.Clip(center).Z;
        // Far offscreen anchors stay in the world when the camera turns away.
        if (depth >= depthLimit) return center;
        float distance = Vector3.Distance(center, camera.Eye);
        if (distance >= 9) return center;
        float weight = Smooth((9 - distance) / 3);
        float slope = camera.ClipDirection(camera.Forward).Z;
        return float.IsFinite(slope) && slope > 0.001f ? center + camera.Forward * (weight * (depthLimit - depth) / slope) : center;
    }

    internal static void Spring(ref Vector3 position, ref Vector3 velocity, Vector3 target, float damping, float dt)
    {
        float decay = MathF.Exp(-damping * dt);
        var error = position - target;
        var step = velocity + damping * error;
        position = target + (error + step * dt) * decay;
        velocity = (velocity - damping * step * dt) * decay;
    }

    private void UpdateWorldAnchors(Vector3 feet, in CameraFrame camera, float dt)
    {
        const float damping = 7;
        foreach (var p in planes)
        {
            if (!p.LivePlacement || p.Recipe != null) continue;
            if (config.EffectiveAnchor != WorldAnchorMode.Elastic)
            {
                p.FollowOffset = null;
                p.SpringVelocity = Vector3.Zero;
                continue;
            }
            if (p.FollowOffset == null)
            {
                p.FollowOffset = p.Center - fromFeet;
                p.SpringCenter = p.Center;
            }
            // Closed-form critically damped spring, including velocity between frames.
            var target = feet + p.FollowOffset.Value;
            Spring(ref p.SpringCenter, ref p.SpringVelocity, target, damping, dt);
            p.Center = WithLensClearance(p.SpringCenter, camera);
        }
    }
}
