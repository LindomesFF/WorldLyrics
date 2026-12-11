using WorldLyrics.Lyrics;
using WorldLyrics.Media;

namespace WorldLyrics.Rendering;

internal enum BoardMode { Follow, Stay, Showcase, Orbit }

internal readonly record struct BoardCaption(string? Text, string? Translation, float Progress, bool Dormant)
{
    internal static BoardCaption Read(Track? track, Sheet? sheet, double seconds, bool translate, float hold)
    {
        int index = sheet?.At(seconds) ?? -1;
        if (track != null && index >= 0 && sheet!.Lines[index] is { Original.Length: > 0 } line)
        {
            double start = line.Ms / 1000d;
            double length = index + 1 < sheet.Lines.Length ? sheet.Lines[index + 1].Ms / 1000d - start : hold;
            return new(line.Original, translate && line.Translation.Length > 0 ? line.Translation : null,
                (float)Math.Clamp((seconds - start) / Math.Max(0.001, length), 0, 1), false);
        }
        return new(track?.Title, null, 0, true);
    }
}

// This companion owns its pose and caption. It never enters the scene's plane or collision pools.
internal sealed class CompanionBoard
{
    private const float FollowSpringRate = 5.0f;
    private const double AutoOrbitDelaySeconds = 1.5;

    internal BoardMode Mode { get; private set; }
    internal bool Ready { get; private set; }
    internal Vector3 Center { get; private set; }
    internal Vector3 Right { get; private set; }
    internal Vector3 Up { get; private set; }
    internal Vector3 Velocity => velocity;
    internal float Closure { get; private set; }
    internal float DisplayScale { get; private set; } = 1;
    internal float Brightness { get; private set; }
    internal float DialAngle { get; private set; }
    internal float Breathing { get; private set; }
    internal BoardCaption Caption { get; private set; }
    internal WorldScene.Feedback Feedback;
    internal SideOrnament.OrnamentState Optics;
    private Vector3 position, velocity, feet, idleOrigin, showOrigin, actorVelocity;
    private float orbitPhase, phase, bank, heading, pitch;
    private double lastTime, idleSeconds;

    internal void Reset()
    {
        Ready = false;
        Mode = BoardMode.Follow;
        Feedback = default;
        Caption = default;
        Optics = default;
        actorVelocity = velocity = default;
        Closure = Brightness = DialAngle = phase = orbitPhase = bank = 0;
        idleSeconds = 0;
        DisplayScale = 1;
    }

    internal void SetMode(BoardMode next)
    {
        Mode = next;
        idleSeconds = 0;
        idleOrigin = feet;
        if (next == BoardMode.Stay && Ready)
        {
            position = Center;
            velocity = default;
        }
        if (next == BoardMode.Showcase) showOrigin = feet;
        if (next == BoardMode.Orbit) orbitPhase = 0;
    }

    internal void ToggleMode(BoardMode next) => SetMode(Mode == next ? BoardMode.Follow : next);

    internal void Update(BoardOptions options, Vector3 actor, float yaw, in CameraFrame camera,
        double time, BoardCaption caption, bool playing)
    {
        double elapsed = Ready ? Math.Max(time - lastTime, 0) : 0;
        float dt = (float)Math.Min(elapsed, 0.25);
        lastTime = time;
        var front = new Vector3(MathF.Sin(yaw), 0, MathF.Cos(yaw));
        var side = Vector3.Cross(front, Vector3.UnitY);
        float lateral = options.LeftShoulder ? -options.Side : options.Side;
        var shoulder = actor + lateral * side + options.Forward * front + options.Height * Vector3.UnitY;
        if (!Ready)
        {
            feet = idleOrigin = showOrigin = actor;
            position = WorldScene.WithLensClearance(shoulder, camera);
        }
        if (Mode == BoardMode.Showcase && Vector3.DistanceSquared(actor, showOrigin) > 1.5f * 1.5f)
            SetMode(BoardMode.Follow);
        bool moving = Vector3.DistanceSquared(actor, idleOrigin) > 0.025f * 0.025f;
        if (moving)
        {
            if (Mode == BoardMode.Orbit) SetMode(BoardMode.Follow);
            idleOrigin = actor;
            idleSeconds = 0;
        }
        else if (Mode == BoardMode.Follow)
        {
            idleSeconds = options.AutoOrbit ? idleSeconds + elapsed : 0;
            if (idleSeconds >= AutoOrbitDelaySeconds) SetMode(BoardMode.Orbit);
        }

        float blend = 1 - MathF.Exp(-5 * dt);
        phase = (phase + dt * 1.55f) % MathF.Tau;
        var target = shoulder;
        if (Mode == BoardMode.Showcase)
        {
            float distance = Math.Clamp(Vector3.Dot(shoulder - camera.Eye, camera.Forward) * 0.62f, 3.25f, 5);
            target = camera.Eye + distance * camera.Forward;
        }
        else if (Mode == BoardMode.Orbit)
        {
            orbitPhase = (orbitPhase + dt * 0.24f) % MathF.Tau;
            var arm = Vector3.Transform(lateral * side + options.Forward * front,
                Quaternion.CreateFromAxisAngle(Vector3.UnitY, orbitPhase));
            target = actor + options.Height * Vector3.UnitY + arm;
        }
        if (Mode is BoardMode.Follow or BoardMode.Orbit)
            target.Y += MathF.Sin(phase) * 0.025f;
        if (Mode != BoardMode.Stay)
            WorldScene.Spring(ref position, ref velocity, WorldScene.WithLensClearance(target, camera), FollowSpringRate, dt);
        Center = Mode == BoardMode.Stay ? position : WorldScene.WithLensClearance(position, camera);

        var observedVelocity = dt > 0 ? (actor - feet) / dt : default;
        var acceleration = dt > 0 ? (observedVelocity - actorVelocity) * (blend / dt) : default;
        actorVelocity = Vector3.Lerp(actorVelocity, observedVelocity, blend);
        feet = actor;
        float lean = Mode == BoardMode.Follow ? Math.Clamp(-Vector3.Dot(acceleration, side) * 0.012f, -0.11f, 0.11f) : 0;
        bank = float.Lerp(bank, lean, blend);

        var normal = options.FacePlayerHeading && Mode != BoardMode.Showcase ? -front : camera.Eye - Center;
        if (normal.LengthSquared() < 1e-6f) normal = -camera.Forward;
        float targetHeading = normal.X * normal.X + normal.Z * normal.Z < 1e-6f ? heading : MathF.Atan2(normal.X, normal.Z);
        float targetPitch = MathF.Asin(Math.Clamp(Vector3.Normalize(normal).Y, -1, 1));
        heading += MathF.IEEERemainder(targetHeading - heading, MathF.Tau) * (Ready ? blend : 1);
        pitch = float.Lerp(pitch, targetPitch, Ready ? blend : 1);
        var levelRight = new Vector3(MathF.Cos(heading), 0, -MathF.Sin(heading));
        var levelUp = new Vector3(-MathF.Sin(heading) * MathF.Sin(pitch), MathF.Cos(pitch), -MathF.Cos(heading) * MathF.Sin(pitch));
        Right = levelRight * MathF.Cos(bank) + levelUp * MathF.Sin(bank);
        Up = levelUp * MathF.Cos(bank) - levelRight * MathF.Sin(bank);
        if (Mode == BoardMode.Orbit) DialAngle = (DialAngle + dt * 0.16f) % MathF.Tau;
        else DialAngle += MathF.IEEERemainder(-DialAngle, MathF.Tau) * blend;
        Closure = float.Lerp(Closure, Mode == BoardMode.Stay ? 1 : 0, blend);
        DisplayScale = float.Lerp(DisplayScale, Mode == BoardMode.Showcase ? 1.15f : 1, blend);
        Breathing = 1 + 0.009f * MathF.Sin(phase) * (1 - Closure);
        float light = !playing ? 0.68f : caption.Dormant ? 0.88f : 1;
        Brightness = float.Lerp(Brightness, light, Ready ? blend : 1);
        Caption = caption;
        Ready = true;
    }
}
