namespace WorldLyrics.Rendering;

// Coordinates follow the glyph atlas: u = 0..1 runs left-to-right. Only Poor (Black orb) shades the glyph vertices.
internal readonly record struct GlyphLighting(LifestyleCue Cue, float Age, float Gain = 1)
{
    internal int Columns => Cue == LifestyleCue.Poor ? 16 : 1;

    private static float Band(float value, float center, float radius) =>
        1 - Motion.Ease(Math.Abs(value - center) / radius, MotionCurve.Smooth);

    internal float Shade(float u)
    {
        if (Cue != LifestyleCue.Poor || Age <= 0 || Age >= 0.86f) return 1;
        float env = MathF.Sin(MathF.PI * (Age / 0.86f)) * Gain;
        float focus = 0.82f + 0.18f * Band(MathF.Abs(u - 0.5f), 0, 0.55f);
        return 1 - 0.62f * env * focus;
    }
}

internal sealed partial class WorldScene
{
    private const double GatherStagger = 0.16;
    private const double GoodPeriod = 1.25, ExcellentPeriod = 1.02, PoorPeriod = 1.28, ExpertPeriod = 1.35, BitePeriod = 1.10;
    private const float FinaleLifetime = 1.50f;

    internal readonly record struct Beat(double Born, float Duration)
    {
        internal bool Active(double now) => Duration > 0 && now >= Born && now < Born + Duration;
        internal float Age(double now) => (float)(now - Born);
    }

    internal struct Feedback
    {
        internal Lifestyle Source;
        internal Beat Condition, Converge, Lift, Bite, Finish;
        internal LifestyleCue Ball;
        internal float ConditionGain, BiteGain;
        internal bool Premium, Golden, HoldingBite;

        internal readonly GlyphLighting Lighting(double now) =>
            Condition.Active(now) && Ball == LifestyleCue.Poor
                ? new(LifestyleCue.Poor, Condition.Age(now), ConditionGain > 0 ? ConditionGain : 1)
                : default;
    }

    private Lifestyle activity;
    private CameraFrame eventCamera;
    private LifestyleCue heldBall;
    private double nextBallPulse, nextBitePulse;
    private int ballPulseCount, bitePulseCount;
    private bool heldBite;

    private void ClearSustainedPulses()
    {
        heldBall = LifestyleCue.None;
        heldBite = false;
        ballPulseCount = bitePulseCount = 0;
    }

    internal void SetFishingBiteHold(bool holding)
    {
        if (holding || !heldBite) return;
        heldBite = false;
        Board.Feedback.HoldingBite = false;
        Board.Feedback.Bite = default;
        foreach (var plane in planes)
            if (plane.Feedback.HoldingBite || plane.Feedback.Bite.Duration > 0)
            {
                plane.Feedback.HoldingBite = false;
                plane.Feedback.Bite = default;
            }
    }

    internal void SetLifestyleContext(Lifestyle source, CameraFrame camera)
    {
        if (Frozen || !config.LifestyleEffects ||
            source == Lifestyle.Craft && !config.CraftEffects || source == Lifestyle.Fish && !config.FishingEffects ||
            source == Lifestyle.Gather && !config.GatheringEffects)
            source = Lifestyle.None;
        if (source != activity || source != Lifestyle.None)
        {
            if (source != activity) ClearSustainedPulses();
            if (source != Board.Feedback.Source || source == Lifestyle.None)
                Board.Feedback = default;
            foreach (var plane in planes)
            {
                var owner = plane.Feedback.Source;
                if (source == Lifestyle.None || owner == Lifestyle.Fish && !config.FishingEffects ||
                    owner == Lifestyle.Craft && !config.CraftEffects || owner == Lifestyle.Gather && !config.GatheringEffects)
                    ClearFeedback(plane);
            }
            activity = source;
        }
        eventCamera = camera;
    }

    private static void ClearFeedback(Plane p) => p.Feedback = default;

    private int CollectTargets(Span<int> indices)
    {
        bool Visible(Plane p)
        {
            if (p.Pattern != null || p.Recipe != null || Time >= ExitTime(p)) return false;
            var clip = eventCamera.Clip(p.AdjustedCenter);
            return clip.Z > PerspectivePlane.Near && MathF.Abs(clip.X) <= clip.Z && MathF.Abs(clip.Y) <= clip.Z;
        }
        int count = 0;
        for (int i = 0; i < planes.Count && count < indices.Length; i++)
            if (!planes[i].Ambient && Visible(planes[i])) indices[count++] = i;
        if (count == 0)
            for (int i = 0; i < planes.Count && count < indices.Length; i++)
                if (planes[i].Ambient && Visible(planes[i])) indices[count++] = i;
        // The extra feedback recipient lives outside the world-plane pool.
        if (config.Board.Enabled) indices[count++] = Capacity;
        return count;
    }

    private ref Feedback TargetFeedback(int index)
    {
        if (index == Capacity) return ref Board.Feedback;
        return ref planes[index].Feedback;
    }

    internal void ApplyLifestyleCue(LifestyleCue cues)
    {
        if ((cues & (LifestyleCue.Normal | LifestyleCue.Finished)) != 0)
        {
            heldBall = LifestyleCue.None;
            Board.Feedback.Ball = LifestyleCue.None;
            Board.Feedback.Condition = default;
            foreach (var plane in planes)
                if (plane.Feedback.Ball != LifestyleCue.None)
                {
                    plane.Feedback.Ball = LifestyleCue.None;
                    plane.Feedback.Condition = default;
                }
        }
        cues &= ~(LifestyleCue.Step | LifestyleCue.Finished | LifestyleCue.Gather | LifestyleCue.Normal);
        if (cues == 0 || Frozen || !config.LifestyleEffects || activity == Lifestyle.None) return;

        Span<int> targets = stackalloc int[Capacity + 1];
        int targetCount = CollectTargets(targets);
        if (targetCount == 0) return;

        bool premium = (cues & (LifestyleCue.HighQuality | LifestyleCue.PremiumFish | LifestyleCue.GatherCollectable)) != 0;
        if (premium || cues.HasFlag(LifestyleCue.Catch))
        {
            bool golden = cues.HasFlag(LifestyleCue.HighQuality);
            if (golden) heldBall = LifestyleCue.None;
            if ((cues & (LifestyleCue.Catch | LifestyleCue.PremiumFish)) != 0) heldBite = false;

            for (int t = 0; t < targetCount; t++)
            {
                ref var f = ref TargetFeedback(targets[t]);
                if (!premium && f.Premium && f.Finish.Active(Time)) continue;
                f = default;
                f.Source = activity;
                f.Premium = premium;
                f.Golden = golden;
                f.Finish = new(Time, FinaleLifetime);
            }
            return;
        }

        if (cues.HasFlag(LifestyleCue.Bite))
        {
            heldBite = true;
            bitePulseCount = 1;
            nextBitePulse = Time + BitePeriod;
            TriggerBiteOnTargets(targets[..targetCount], 1f, Time);
            return;
        }

        var ball = cues & (LifestyleCue.Good | LifestyleCue.Excellent | LifestyleCue.Poor | LifestyleCue.Expert);
        if (ball != 0)
        {
            heldBall = ball;
            ballPulseCount = 1;
            nextBallPulse = Time + BallPeriod(ball);
            TriggerBallOnTargets(targets[..targetCount], ball, 1f, Time);
        }

        if ((cues & (LifestyleCue.MultipleItems | LifestyleCue.IntegrityRestored)) == 0) return;
        for (int t = 0; t < targetCount; t++)
        {
            ref var f = ref TargetFeedback(targets[t]);
            if (f.Premium && f.Finish.Active(Time) || f.Bite.Active(Time)) continue;
            if (f.Condition.Active(Time) && f.Ball != LifestyleCue.Expert) continue;
            f.Source = activity;
            f.Condition = default;
            if (cues.HasFlag(LifestyleCue.IntegrityRestored))
            {
                f.Converge = new(Time, 0.73f);
                if (f.Lift.Duration > 0 && f.Lift.Born >= Time)
                    f.Lift = f.Lift with { Born = Time + GatherStagger };
            }
            if (cues.HasFlag(LifestyleCue.MultipleItems))
            {
                double start = f.Converge.Active(Time) ? Math.Max(Time, f.Converge.Born + GatherStagger) : Time + GatherStagger;
                f.Lift = new(start, 0.84f);
            }
        }
    }

    private static double BallPeriod(LifestyleCue ball) => ball switch
    {
        LifestyleCue.Good => GoodPeriod,
        LifestyleCue.Excellent => ExcellentPeriod,
        LifestyleCue.Poor => PoorPeriod,
        _ => ExpertPeriod,
    };

    private static float BallDuration(LifestyleCue ball) => ball switch
    {
        LifestyleCue.Good => 0.74f,
        LifestyleCue.Excellent => 0.96f,
        LifestyleCue.Poor => 0.86f,
        LifestyleCue.Expert => 1.10f,
        _ => 0,
    };

    private void TriggerBiteOnTargets(ReadOnlySpan<int> targets, float gain, double born)
    {
        for (int t = 0; t < targets.Length; t++)
        {
            ref var f = ref TargetFeedback(targets[t]);
            if (f.Premium && f.Finish.Active(Time)) continue;
            f.Source = Lifestyle.Fish;
            f.HoldingBite = true;
            f.Bite = new(born, 0.82f);
            f.BiteGain = gain;
            f.Condition = f.Converge = f.Lift = default;
        }
    }

    private void TriggerBallOnTargets(ReadOnlySpan<int> targets, LifestyleCue ball, float gain, double born)
    {
        for (int t = 0; t < targets.Length; t++)
        {
            ref var f = ref TargetFeedback(targets[t]);
            if (f.Premium && f.Finish.Active(Time) || f.Bite.Active(Time)) continue;
            if (ball == LifestyleCue.Expert && (f.Converge.Active(Time) || Time < f.Lift.Born + f.Lift.Duration && f.Lift.Duration > 0))
                continue;
            f.Source = Lifestyle.Craft;
            f.Ball = ball;
            f.ConditionGain = gain;
            f.Condition = new(born, BallDuration(ball));
            if (ball is LifestyleCue.Good or LifestyleCue.Excellent or LifestyleCue.Poor)
                f.Converge = f.Lift = default;
        }
    }

    private void AdvanceLifestylePulses()
    {
        if (Frozen || !config.LifestyleEffects || activity == Lifestyle.None) return;

        Span<int> targets = stackalloc int[Capacity + 1];
        int targetCount = CollectTargets(targets);
        if (targetCount == 0) return;

        if (heldBite && activity == Lifestyle.Fish && config.FishingEffects && Time >= nextBitePulse)
        {
            bitePulseCount++;
            double period = BitePeriod;
            double born = Time - nextBitePulse < period ? nextBitePulse : Time;
            nextBitePulse = born + period;
            TriggerBiteOnTargets(targets[..targetCount], 0.75f, born);
        }

        if (heldBall != LifestyleCue.None && activity == Lifestyle.Craft && config.CraftEffects && Time >= nextBallPulse)
        {
            ballPulseCount++;
            double period = BallPeriod(heldBall);
            double born = Time - nextBallPulse < period ? nextBallPulse : Time;
            nextBallPulse = born + period;
            float gain = heldBall == LifestyleCue.Poor ? 0.82f : 0.76f;
            TriggerBallOnTargets(targets[..targetCount], heldBall, gain, born);
        }
    }
}
