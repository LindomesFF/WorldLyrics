namespace WorldLyrics.Rendering;

internal sealed partial class WorldScene
{
    // Measure over several frames. On high-refresh displays the game may report the
    // same position twice, followed by a step too large for the per-frame collision test.
    private Vector3? sampleFeet;
    private double sampleTime;
    private Vector3 travelVelocity;
    private bool sampleInFlight;

    private void SampleTravel(Vector3 player, float dt, bool inFlight, bool gpose)
    {
        if (Frozen || gpose || !config.AdaptToMovement || !config.SupportsMovement)
        {
            sampleFeet = null;
            travelVelocity = default;
            return;
        }

        if (!inFlight) travelVelocity.Y = 0;
        double elapsed = realTime - sampleTime;
        if (sampleFeet is not { } start || lastFeet is not { } previous ||
            realTime - lastDrawTime is <= 0 or > 0.25 ||
            Vector3.DistanceSquared(previous, player) > Math.Max(1f, 900f * dt * dt))
            travelVelocity = default;
        else if (player == previous)
        {
            // End each window on a fresh position, not a duplicate render frame.
            if (elapsed < 0.10) return;
            travelVelocity = default;
        }
        else if (elapsed < 0.06) return;
        else
        {
            var velocity = (player - start) / (float)elapsed;
            if (!inFlight || !sampleInFlight) velocity.Y = 0;
            // Reject discontinuities and settle promptly when movement stops or reverses.
            float speedSquared = velocity.LengthSquared();
            if (!(speedSquared is > 0.16f and <= 900f)) travelVelocity = default;
            else if (Vector3.Dot(velocity, travelVelocity) <= 0) travelVelocity = velocity;
            else travelVelocity = Vector3.Lerp(travelVelocity, velocity, 1 - MathF.Exp(-18 * (float)elapsed));
        }
        sampleFeet = player;
        sampleTime = realTime;
        sampleInFlight = inFlight;
    }

    private readonly record struct TravelPlacement(Vector3 Heading, float Distance, float Rise, float Spread, float Focus);

    private TravelPlacement PredictPlacement(Vector3 front, double? remainingSeconds)
    {
        float spread = Math.Clamp(config.RandomSpreadDeg, 5f, 180f) * MathF.PI / 180f;
        float baseline = config.Distance;
        var original = new TravelPlacement(front, baseline, 0, spread, 0);
        if (Frozen || !config.AdaptToMovement || !config.SupportsMovement || travelVelocity == default)
            return original;

        var side = Vector3.Cross(front, Vector3.UnitY);
        float turn = 0;
        float forward = Vector3.Dot(front, travelVelocity);
        if (config.Placement == SpawnMode.ForwardFan)
        {
            // Keep the narrowed cone inside the user's fan and never chase a backwards path.
            if (forward < -0.4f) return original;
            float lateral = Vector3.Dot(travelVelocity, side);
            float limit = Math.Min(spread, MathF.PI / 3);
            turn = Math.Clamp(MathF.Atan2(lateral, forward), -limit, limit);
            forward = forward * MathF.Cos(turn) + lateral * MathF.Sin(turn);
        }

        forward = Math.Max(0, forward);
        float speed = new Vector2(forward, travelVelocity.Y).Length();
        if (speed <= 0.4f) return original;
        // Use wall-clock time left, independent of the full sweep duration. Keep very
        // short phrases readable and long instrumental gaps within the viewing range.
        float seconds = remainingSeconds is > 0 and < double.PositiveInfinity
            ? (float)Math.Clamp(remainingSeconds.Value, 0.9, 3.8)
            : baseline / 6;
        float reach = Math.Clamp(speed * seconds, Math.Max(3, baseline * 0.5f), Math.Min(35, baseline * 2.5f));
        float moving = Smooth((speed - 0.4f) / 1.6f);
        float distance = float.Lerp(baseline, Math.Max(3, reach * forward / speed), moving);
        float rise = moving * reach * travelVelocity.Y / speed;
        float focus = 0.35f * moving + 0.65f * Smooth((speed - 0.4f) / 5.6f);
        float halfAngle = float.Lerp(spread, Math.Min(spread, MathF.Atan(0.4f / distance)), focus);
        float margin = Math.Max(0, spread - halfAngle);
        turn = Math.Clamp(turn * focus, -margin, margin);
        var heading = turn == 0 ? front : front * MathF.Cos(turn) + side * MathF.Sin(turn);
        return new(heading, distance, rise, halfAngle, focus);
    }
}
