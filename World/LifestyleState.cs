namespace WorldLyrics;

internal enum Lifestyle { None, Craft, Fish, Gather }

[Flags]
internal enum LifestyleCue
{
    None = 0, Step = 1, Good = 2, Excellent = 4, Finished = 8, HighQuality = 16,
    Bite = 32, Catch = 64, Gather = 128, IntegrityRestored = 256, MultipleItems = 512,
    Poor = 1024, Expert = 2048, Normal = 4096, PremiumFish = 8192, GatherCollectable = 16384,
}
