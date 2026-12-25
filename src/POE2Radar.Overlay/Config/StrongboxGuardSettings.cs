using POE2Radar.Core.Game;

namespace POE2Radar.Overlay.Config;

/// <summary>
/// Strongbox roll guard: while the hovered strongbox shows the target mod line, physical left clicks
/// are swallowed so a currency click cannot reroll it. Off by default; toggled in game with
/// <see cref="ToggleVk"/> and saved.
/// </summary>
public sealed class StrongboxGuardSettings
{
    public const int DefaultToggleVk = 0x72;   // F3
    public const int DefaultCycleVk = 0x71;    // F2

    // Keys the overlay already polls (F5 expedition default, F6/F7 paths, F8 flask, F9 quit, F10 atlas, F12 dashboard).
    private static readonly int[] ReservedVks = [0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7B];

    public bool Enabled { get; set; }

    /// <summary>1 = guard "increased Rarity of Items Dropped from Strongbox Monsters" AND "increased Effectiveness of
    /// Strongbox Monsters" (both must be present), 2 = guard rare monster packs.
    /// Switched in game with <see cref="CycleVk"/> and saved.</summary>
    public int Stage { get; set; } = (int)StrongboxStage.Rarity;

    /// <summary>.NET regex for the stage-1 line. Group <c>n</c> carries the percentage.</summary>
    public string RarityPattern { get; set; } = StrongboxModMatcher.DefaultRarityPattern;

    /// <summary>.NET regex for the stage-1 effectiveness line. Group <c>n</c> carries the percentage.</summary>
    public string EffectivenessPattern { get; set; } = StrongboxModMatcher.DefaultEffectivenessPattern;

    /// <summary>Smallest effectiveness percentage that counts as a stage-1 hit. Rolls seen so far: 25 and 27; no tier
    /// range is known, so the default accepts any value (1).</summary>
    public int MinEffectivenessPercent { get; set; } = 1;

    /// <summary>Smallest rarity percentage that counts as a stage-1 hit. 60 is the lower bound of the "(60-100)" tier shown on the
    /// user's screenshot ("95(60-100)% increased Rarity of Items Dropped from Strongbox Monsters"); lower rolls seen so
    /// far were 50 and 54. Assumes the lower tier tops out below 60. 1 accepts any value.</summary>
    public int MinRarityPercent { get; set; } = 60;

    /// <summary>Smallest "Guarded by N packs of Rare Monsters" count that counts as a hit. 1 accepts any count.</summary>
    public int MinRarePacks { get; set; } = 1;

    /// <summary>.NET regex over a UI text. Optional named group <c>n</c> carries the pack count.</summary>
    public string Pattern { get; set; } = StrongboxModMatcher.DefaultRarePacksPattern;

    /// <summary>Virtual-key code for the in-game on/off toggle. 0 disables the hotkey.</summary>
    public int ToggleVk { get; set; } = DefaultToggleVk;

    /// <summary>Virtual-key code that switches between stage 1 and stage 2. 0 disables the hotkey.</summary>
    public int CycleVk { get; set; } = DefaultCycleVk;

    public StrongboxGuardSettings Sanitize()
    {
        MinRarePacks = Math.Clamp(MinRarePacks, 1, 99);
        MinRarityPercent = Math.Clamp(MinRarityPercent, 1, 999);
        MinEffectivenessPercent = Math.Clamp(MinEffectivenessPercent, 1, 999);
        if (Stage is not ((int)StrongboxStage.Rarity or (int)StrongboxStage.RareMonsters)) Stage = (int)StrongboxStage.Rarity;
        if (!StrongboxModMatcher.IsValidPattern(Pattern))
        {
            Console.Error.WriteLine("Strongbox guard: rare-packs pattern is blank or invalid, using the default.");
            Pattern = StrongboxModMatcher.DefaultRarePacksPattern;
        }
        if (!StrongboxModMatcher.IsValidPattern(RarityPattern))
        {
            Console.Error.WriteLine("Strongbox guard: rarity pattern is blank or invalid, using the default.");
            RarityPattern = StrongboxModMatcher.DefaultRarityPattern;
        }
        if (!StrongboxModMatcher.IsValidPattern(EffectivenessPattern))
        {
            Console.Error.WriteLine("Strongbox guard: effectiveness pattern is blank or invalid, using the default.");
            EffectivenessPattern = StrongboxModMatcher.DefaultEffectivenessPattern;
        }
        ToggleVk = SanitizeKey(ToggleVk, DefaultToggleVk, "toggle");
        CycleVk = SanitizeKey(CycleVk, DefaultCycleVk, "stage-switch");
        if (ToggleVk != 0 && ToggleVk == CycleVk)
        {
            Console.Error.WriteLine("Strongbox guard: toggle and stage-switch hotkeys are the same key, using F3 and F2.");
            ToggleVk = DefaultToggleVk;
            CycleVk = DefaultCycleVk;
        }
        return this;
    }

    private static int SanitizeKey(int vk, int fallback, string what)
    {
        if (vk == 0 || (vk is >= 0x70 and <= 0x87 && Array.IndexOf(ReservedVks, vk) < 0)) return vk;
        Console.Error.WriteLine($"Strongbox guard: {what} hotkey 0x{vk:X} is unusable or reserved, using 0x{fallback:X}.");
        return fallback;
    }
}
