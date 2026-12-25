using System.Diagnostics;
using System.Text.RegularExpressions;

namespace POE2Radar.Core.Game;

public sealed partial class Poe2Live
{
    public enum StrongboxModState
    {
        /// <summary>Cursor is not over a strongbox entity (or the hover chain read nothing).</summary>
        NotHoveringStrongbox = 0,
        /// <summary>A strongbox is hovered and the UI walk finished, but no strongbox label text is visible at all.</summary>
        NoLabelText,
        /// <summary>The UI walk hit its budget before finishing. A partial read is a failure, not "absent".</summary>
        Unreadable,
        /// <summary>Strongbox labels are visible but none could be tied to the hovered box. Never blocks.</summary>
        LabelNotMatched,
        /// <summary>The hovered box's own label lacks the active stage's target line, or has it below the minimum.</summary>
        ModAbsent,
        /// <summary>The hovered box's own label shows the active stage's target line with at least the minimum value.</summary>
        ModPresent,
    }

    /// <summary>Game-window client size in pixels and the cursor in the same client coordinates.</summary>
    public readonly record struct StrongboxView(float Width, float Height, float CursorX, float CursorY);

    public readonly record struct StrongboxLabelInfo(string Name, int RarePacks, int RarityPercent, int EffectivenessPercent,
        float X, float Y, float W, float H, float Distance, bool HasCursor, bool Chosen);

    /// <summary><c>RarePacks</c>, <c>RarityPercent</c> and <c>EffectivenessPercent</c> are the values on the chosen label (0 = line absent).</summary>
    public readonly record struct StrongboxScan(StrongboxModState State, nint Entity, int RarePacks, int RarityPercent,
        int EffectivenessPercent, int Visited, long ElapsedMs, IReadOnlyList<StrongboxLabelInfo> Labels, System.Numerics.Vector2? BoxScreen)
    {
        public string ChosenName
        {
            get
            {
                foreach (var l in Labels) if (l.Chosen) return l.Name;
                return string.Empty;
            }
        }
    }

    // Metadata fragment already used by this reader for strongbox chests (see the ReadChestSpirits call site).
    private const string StrongboxMetadataFragment = "StrongBoxes";
    private const int StrongboxMaxElements = 6000;
    private const int StrongboxScanBudgetMs = 200;
    // UNCALIBRATED: a label further than this fraction of the window's long side from the box's screen point is not
    // accepted as that box's label (labels are pushed apart when they overlap, so they can sit off their box).
    private const float StrongboxMaxLabelDistanceFraction = 0.30f;
    private static readonly IReadOnlyList<StrongboxLabelInfo> NoStrongboxLabels = [];

    private sealed class StrongboxLabelAcc
    {
        public readonly List<nint> TextElements = new();
        public bool Anchor;
        public int Packs;
        public int Rarity;
        public int Effectiveness;
        public string Name = string.Empty;
    }

    /// <summary>
    /// Every nearby strongbox keeps a persistent world label that lists its mods, so the mod text of OTHER boxes is
    /// always on screen. This groups visible text by label root, picks the label that belongs to the hovered box
    /// and judges only that one. Pick order: labels under the cursor first, otherwise all labels; then the one
    /// whose rectangle is nearest to the hovered box's projected screen point (WorldToScreen, same math as the
    /// overlay's nameplates). Without a box point only a single unambiguous label is accepted.
    /// Walks visible branches only (hidden panels keep stale text). One thread per instance.
    /// </summary>
    public StrongboxScan ScanHoveredStrongbox(nint inGameState, StrongboxRules rules, StrongboxStage stage,
        StrongboxView view, CancellationToken ct = default)
    {
        var entity = MouseOverEntity(inGameState);
        if (entity == 0 || !ReadMetadata(entity).Contains(StrongboxMetadataFragment, StringComparison.Ordinal))
            return new(StrongboxModState.NotHoveringStrongbox, entity, 0, 0, 0, 0, 0, NoStrongboxLabels, null);

        var watch = Stopwatch.StartNew();
        var root = Ptr(inGameState + Poe2.InGameState.UiRoot);
        if (root == 0)
            return new(StrongboxModState.Unreadable, entity, 0, 0, 0, 0, watch.ElapsedMilliseconds, NoStrongboxLabels, null);

        var labels = new Dictionary<nint, StrongboxLabelAcc>();
        var queue = new Queue<(nint El, int Depth, nint LabelRoot)>(256);
        var visited = new HashSet<nint>();
        var complete = true;
        queue.Enqueue((root, 0, 0));
        while (queue.Count > 0)
        {
            if (visited.Count >= StrongboxMaxElements || watch.ElapsedMilliseconds >= StrongboxScanBudgetMs || ct.IsCancellationRequested)
            {
                complete = false;
                break;
            }
            var (el, depth, labelRoot) = queue.Dequeue();
            if (el == 0 || !visited.Add(el)) continue;
            if (el != root && (Ptr(el + Poe2.UiElement.Self) != el || !IsVisible(el))) continue;
            if (depth == Poe2.StrongboxLabel.RootDepth) labelRoot = el;

            if (labelRoot != 0)
            {
                var text = ReadStdWString(el + Poe2.UiElement.Text);
                if (text.Length > 0)
                {
                    if (!labels.TryGetValue(labelRoot, out var acc)) labels[labelRoot] = acc = new StrongboxLabelAcc();
                    if (acc.TextElements.Count < 64) acc.TextElements.Add(el);
                    acc.Anchor |= StrongboxModMatcher.IsLabelAnchor(text);
                    if (StrongboxModMatcher.TryMatchValue(rules.RarePacks, text, out var packs)) acc.Packs = Math.Max(acc.Packs, packs);
                    if (StrongboxModMatcher.TryMatchValue(rules.Rarity, text, out var rarity)) acc.Rarity = Math.Max(acc.Rarity, rarity);
                    if (StrongboxModMatcher.TryMatchValue(rules.Effectiveness, text, out var effect)) acc.Effectiveness = Math.Max(acc.Effectiveness, effect);
                    if (acc.Name.Length == 0) acc.Name = StrongboxNameLine(text);
                }
            }

            if (!ChildSpan(el, out var first, out var count)) continue;
            for (var i = 0; i < count; i++)
            {
                var child = Ptr(first + (nint)(i * 8));
                if (child != 0) queue.Enqueue((child, depth + 1, labelRoot));
            }
        }

        if (!complete)
            return new(StrongboxModState.Unreadable, entity, 0, 0, 0, visited.Count, watch.ElapsedMilliseconds, NoStrongboxLabels, null);

        // Strongbox labels = label roots that carry the "Guarded by" line, with their text rectangles unioned.
        var cand = new List<(StrongboxLabelAcc Acc, float X, float Y, float W, float H)>();
        var anyAnchor = false;
        foreach (var acc in labels.Values)
        {
            if (!acc.Anchor) continue;
            anyAnchor = true;
            float l = float.MaxValue, t = float.MaxValue, r = float.MinValue, b = float.MinValue;
            foreach (var te in acc.TextElements)
            {
                if (!TryUiElementRect(te, view.Width, view.Height, out var x, out var y, out var w, out var h)) continue;
                if (!float.IsFinite(x + y + w + h)) continue;
                l = Math.Min(l, x); t = Math.Min(t, y); r = Math.Max(r, x + w); b = Math.Max(b, y + h);
            }
            if (r > l && b > t) cand.Add((acc, l, t, r - l, b - t));
        }
        if (!anyAnchor)
            return new(StrongboxModState.NoLabelText, entity, 0, 0, 0, visited.Count, watch.ElapsedMilliseconds, NoStrongboxLabels, null);

        System.Numerics.Vector2? box = null;
        if (EntityWorld(entity) is { } world && CameraMatrix(inGameState) is { } m)
        {
            var cw = world.X * m[3] + world.Y * m[7] + world.Z * m[11] + m[15];
            if (cw > 0.0001f)
            {
                var cx = world.X * m[0] + world.Y * m[4] + world.Z * m[8] + m[12];
                var cy = world.X * m[1] + world.Y * m[5] + world.Z * m[9] + m[13];
                var sx = (cx / cw / 2f + 0.5f) * view.Width;
                var sy = (0.5f - cy / cw / 2f) * view.Height;
                if (float.IsFinite(sx + sy)) box = new System.Numerics.Vector2(sx, sy);
            }
        }

        var infos = new List<StrongboxLabelInfo>(cand.Count);
        var underCursor = new bool[cand.Count];
        var dist = new float[cand.Count];
        var anyUnder = false;
        for (var i = 0; i < cand.Count; i++)
        {
            var c = cand[i];
            underCursor[i] = view.CursorX >= c.X && view.CursorX <= c.X + c.W && view.CursorY >= c.Y && view.CursorY <= c.Y + c.H;
            anyUnder |= underCursor[i];
            dist[i] = box is { } p ? RectDistance(p.X, p.Y, c.X, c.Y, c.W, c.H) : -1f;
        }

        var chosen = -1;
        if (box is null)
        {
            // No box point: accept only an unambiguous single candidate.
            if (cand.Count == 1) chosen = 0;
            else if (anyUnder)
            {
                var n = 0;
                for (var i = 0; i < cand.Count; i++) if (underCursor[i]) { n++; chosen = i; }
                if (n != 1) chosen = -1;
            }
        }
        else
        {
            var best = float.MaxValue;
            for (var i = 0; i < cand.Count; i++)
            {
                if (anyUnder && !underCursor[i]) continue;
                if (dist[i] < best) { best = dist[i]; chosen = i; }
            }
            if (chosen >= 0 && !anyUnder && best > StrongboxMaxLabelDistanceFraction * Math.Max(view.Width, view.Height))
                chosen = -1;
        }

        for (var i = 0; i < cand.Count; i++)
        {
            var c = cand[i];
            infos.Add(new StrongboxLabelInfo(c.Acc.Name, c.Acc.Packs, c.Acc.Rarity, c.Acc.Effectiveness, c.X, c.Y, c.W, c.H, dist[i], underCursor[i], i == chosen));
        }

        if (chosen < 0)
            return new(StrongboxModState.LabelNotMatched, entity, 0, 0, 0, visited.Count, watch.ElapsedMilliseconds, infos, box);
        var packsChosen = cand[chosen].Acc.Packs;
        var rarityChosen = cand[chosen].Acc.Rarity;
        var effectChosen = cand[chosen].Acc.Effectiveness;
        var state = StrongboxModMatcher.IsHit(stage, packsChosen, rarityChosen, effectChosen,
                rules.MinRarePacks, rules.MinRarityPercent, rules.MinEffectivenessPercent)
            ? StrongboxModState.ModPresent
            : StrongboxModState.ModAbsent;
        return new(state, entity, packsChosen, rarityChosen, effectChosen, visited.Count, watch.ElapsedMilliseconds, infos, box);
    }

    private static float RectDistance(float px, float py, float x, float y, float w, float h)
    {
        var dx = Math.Max(Math.Max(x - px, 0f), px - (x + w));
        var dy = Math.Max(Math.Max(y - py, 0f), py - (y + h));
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>The label's title line: the first line naming a "Strongbox" that is not a monster-effect mod line.</summary>
    private static string StrongboxNameLine(string text)
    {
        foreach (var raw in text.Split('\n'))
        {
            if (!raw.Contains("Strongbox", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("Monsters", StringComparison.OrdinalIgnoreCase)) continue;
            var line = raw.Trim();
            return line.Length <= 48 ? line : line[..48];
        }
        return string.Empty;
    }
}
