namespace WorldLyrics.Rendering;

internal readonly record struct ActorAnchor(Vector3 Position, float Yaw);
internal readonly record struct PoseAnchor(Vector3 Origin, Vector3 Right, Vector3 Up, Vector3 Forward)
{
    private bool OnActor { get; init; }
    internal Vector3 MultilineOrigin => OnActor ? Origin + Forward * 2.25f + Up * 0.45f : Origin;
    public Vector3 ToLocal(Vector3 v) => new(Vector3.Dot(v, Right), Vector3.Dot(v, Up), Vector3.Dot(v, Forward));
    public Vector3 ToWorld(Vector3 v) => Right * v.X + Up * v.Y + Forward * v.Z;

    internal static PoseAnchor Resolve(PoseAnchorKind kind, in CameraFrame camera, ActorAnchor player,
                                       float distance, float elevation)
    {
        if (kind == PoseAnchorKind.Player)
        {
            var actor = player;
            var front = new Vector3(MathF.Sin(actor.Yaw), 0, MathF.Cos(actor.Yaw));
            return new(actor.Position + Vector3.UnitY * elevation, Vector3.Cross(front, Vector3.UnitY), Vector3.UnitY, front) { OnActor = true };
        }
        var vp = camera.ViewProjection;
        var x = new Vector3(vp.M11, vp.M21, vp.M31);
        x -= Vector3.Dot(x, camera.Forward) * camera.Forward;
        if (x.LengthSquared() < 1e-6f)
            x = Vector3.Cross(camera.Forward, Math.Abs(camera.Forward.Y) > 0.99f ? Vector3.UnitZ : Vector3.UnitY);
        var right = Vector3.Normalize(x);
        return new(camera.Eye + camera.Forward * distance, right, Vector3.Cross(right, camera.Forward), camera.Forward);
    }
}
