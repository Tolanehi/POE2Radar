using System.Globalization;
using System.Text.RegularExpressions;

namespace POE2Radar.Core.Game;

/// <summary>
/// Pure text matching for the strongbox hover tooltip. No game access, so it is checkable offline.
/// Wording provenance: the two tooltip screenshots supplied for this ticket (English client):
/// "Guarded by 2 packs of Rare Monsters" is the target line, "Guarded by 8 packs of Monsters" is the
/// ordinary line that must NOT match. Other client languages need a different pattern in settings.
/// </summary>
public static class StrongboxModMatcher
{
    /// <summary>Group <c>n</c> is the pack count. A custom pattern without that group counts as one.</summary>
    public const string DefaultRarePacksPattern = @"Guarded\s+by\s+(?<n>\d{1,3})\s+packs?\s+of\s+Rare\s+Monsters";

    /// <summary>
    /// Stage-1 target. Wording from the user's two screenshots ("50% increased Rarity of Items Dropped from
    /// Strongbox Monsters", "54% increased ..."). Group <c>n</c> is the rolled percentage. An optional range
    /// annotation right after the number ("95(60-100)% increased ...", seen in a later screenshot) is skipped.
    /// The similar line "69% more Rarity of Contained Items" is a different mod and must not match.
    /// </summary>
    public const string DefaultRarityPattern = @"(?<n>\d{1,3})(?:\s*\(\d{1,3}\s*-\s*\d{1,3}\))?%\s+increased\s+Rarity\s+of\s+Items\s+Dropped\s+from\s+Strongbox\s+Monsters";

    /// <summary>
    /// Stage-1 second target. Wording from the user's screenshots ("27% increased Effectiveness of Strongbox
    /// Monsters", "25% increased ..."). Group <c>n</c> is the percentage.
    /// </summary>
    public const string DefaultEffectivenessPattern = @"(?<n>\d{1,3})(?:\s*\(\d{1,3}\s*-\s*\d{1,3}\))?%\s+increased\s+Effectiveness\s+of\s+Strongbox\s+Monsters";

    // UI texts carry markup. Two forms are confirmed by the user's live dumps:
    //   "<spiritprimal>{<size:+2>{Protected by ...}}"                                  (tags and braces)
    //   "30% increased [MonsterEffectiveness|Effectiveness] of Strongbox Monsters"     (keyword link [Key|Shown text])
    // Matching runs on the text with links reduced to their shown text and tags/braces removed. A bare "[Shown text]"
    // link is treated the same way (plausible, not seen yet).
    private static readonly Regex Link = new(@"\[(?:[^\[\]|]*\|)?([^\[\]|]*)\]", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
    private static readonly Regex Markup = new(@"<[^<>]*>|[{}]", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(50);

    public static bool IsValidPattern(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return false;
        try { _ = new Regex(pattern, Options, MatchTimeout); return true; }
        catch (ArgumentException) { return false; }
    }

    /// <summary>Compiles the pattern, falling back to <see cref="DefaultRarePacksPattern"/> when it is blank or invalid.</summary>
    public static Regex Compile(string? pattern) => Compile(pattern, DefaultRarePacksPattern);

    /// <summary>Compiles the pattern, falling back to <paramref name="fallback"/> when it is blank or invalid.</summary>
    public static Regex Compile(string? pattern, string fallback) =>
        new(IsValidPattern(pattern) ? pattern! : fallback, Options, MatchTimeout);

    /// <summary>
    /// Whether the active stage's target is satisfied. Minimums below 1 count as 1. Stage 1 needs BOTH the rarity and
    /// the effectiveness line; stage 2 needs the rare monster packs line.
    /// </summary>
    public static bool IsHit(StrongboxStage stage, int rarePacks, int rarityPercent, int effectivenessPercent,
        int minRarePacks, int minRarityPercent, int minEffectivenessPercent) =>
        stage == StrongboxStage.Rarity
            ? rarityPercent >= Math.Max(1, minRarityPercent) && effectivenessPercent >= Math.Max(1, minEffectivenessPercent)
            : rarePacks >= Math.Max(1, minRarePacks);

    /// <summary>True when <paramref name="text"/> holds the target line. <paramref name="packs"/> is the largest value found (pack count or percentage).</summary>
    public static bool TryMatchValue(Regex rule, string? text, out int packs)
    {
        packs = 0;
        if (string.IsNullOrEmpty(text)) return false;
        try
        {
            if (text.AsSpan().IndexOf('[') >= 0) text = Link.Replace(text, "$1");
            if (text.AsSpan().IndexOfAny('<', '{') >= 0) text = Markup.Replace(text, string.Empty);
            var any = false;
            foreach (Match m in rule.Matches(text))
            {
                any = true;
                var n = m.Groups["n"].Success &&
                        int.TryParse(m.Groups["n"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed : 1;
                packs = Math.Max(packs, n);
            }
            return any;
        }
        catch (RegexMatchTimeoutException)
        {
            packs = 0;
            return false;
        }
    }

    /// <summary>
    /// True for a line that every strongbox label carries ("Guarded by N packs of Monsters", seen in all label
    /// screenshots and the live dump). Used to tell strongbox labels from other world labels.
    /// </summary>
    public static bool IsLabelAnchor(string? text) =>
        !string.IsNullOrEmpty(text) && text.Contains("Guarded by", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Which mods the guard protects: 1 = Strongbox Monsters rarity AND effectiveness, 2 = rare monster packs.</summary>
public enum StrongboxStage
{
    Rarity = 1,
    RareMonsters = 2,
}

/// <summary>Compiled patterns and minimums for both stages.</summary>
public readonly record struct StrongboxRules(System.Text.RegularExpressions.Regex RarePacks, int MinRarePacks,
    System.Text.RegularExpressions.Regex Rarity, int MinRarityPercent,
    System.Text.RegularExpressions.Regex Effectiveness, int MinEffectivenessPercent);
