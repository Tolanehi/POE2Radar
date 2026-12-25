using System.Diagnostics;
using System.Runtime.InteropServices;
using POE2Radar.Core;
using POE2Radar.Core.Game;

namespace POE2Radar.Research;

/// <summary>
/// Validates the strongbox roll guard on the live build. Stand near several strongboxes, hover ONE, then run
/// <c>--strongbox [--samples N] [--interval ms] [--stage 1|2] [--pattern regex] [--min-packs N] [--rarity-pattern regex] [--min-rarity N] [--effectiveness-pattern regex] [--min-effectiveness N]</c>. Every sample prints the state,
/// the hovered box's projected screen point, and every strongbox label with its rectangle, distance to that point,
/// cursor containment and rare-pack count; the label picked for the hovered box is marked with *.
/// Run it once on a clean box and once on the box with the mod, and send the output.
/// </summary>
internal static class StrongboxProbe
{
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point p);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(nint hWnd, ref Point p);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hWnd, out Rect r);

    public static int Run(ProcessHandle process, MemoryReader reader, int samples, int intervalMs, string? pattern, int minPacks,
        string? rarityPattern, int minRarity, int stageNumber, string? effectivenessPattern, int minEffectiveness)
    {
        nint gsSlot = 0;
        foreach (var pat in AobPatterns.GameStateRefs)
            foreach (var s in AobScanner.ScanForResolvedAddresses(process, reader, pat).Distinct())
                if (new Poe2Live(reader, s).TryResolve(out _, out _, out _)) { gsSlot = s; break; }
        if (gsSlot == 0) { Console.WriteLine("Chain not resolved."); return 1; }

        var hwnd = Process.GetProcessById(process.ProcessId).MainWindowHandle;
        if (hwnd == 0) { Console.WriteLine("Game window not found."); return 1; }

        var live = new Poe2Live(reader, gsSlot);
        var rules = new StrongboxRules(StrongboxModMatcher.Compile(pattern), minPacks,
            StrongboxModMatcher.Compile(rarityPattern, StrongboxModMatcher.DefaultRarityPattern), minRarity,
            StrongboxModMatcher.Compile(effectivenessPattern, StrongboxModMatcher.DefaultEffectivenessPattern), minEffectiveness);
        var stage = stageNumber == 2 ? StrongboxStage.RareMonsters : StrongboxStage.Rarity;
        Console.WriteLine($"\nRare packs pattern: {rules.RarePacks}  (min {Math.Max(1, minPacks)})");
        Console.WriteLine($"Rarity pattern:     {rules.Rarity}  (min {Math.Max(1, minRarity)}%)");
        Console.WriteLine($"Effectiveness pattern: {rules.Effectiveness}  (min {Math.Max(1, minEffectiveness)}%)");
        Console.WriteLine($"Active stage: {stage}; label root depth {Poe2.StrongboxLabel.RootDepth}");
        Console.WriteLine($"Hover chain: InGameState+0x{Poe2.MouseOver.HostFromInGameState:X} -> +0x{Poe2.MouseOver.SubFromHost:X} -> +0x{Poe2.MouseOver.EntityFromSub:X}; UiRoot +0x{Poe2.InGameState.UiRoot:X}; Text +0x{Poe2.UiElement.Text:X}");
        Console.WriteLine($"Hover ONE strongbox now. {samples} samples, {intervalMs} ms apart.\n");

        var counts = new Dictionary<Poe2Live.StrongboxModState, int>();
        for (var i = 0; i < samples; i++)
        {
            if (!live.TryResolve(out var igs, out _, out _)) { Console.WriteLine($"[{i,3}] chain lost"); Thread.Sleep(intervalMs); continue; }
            if (!GetClientRect(hwnd, out var rc) || !GetCursorPos(out var cp) || !ScreenToClient(hwnd, ref cp))
            { Console.WriteLine($"[{i,3}] window/cursor read failed"); Thread.Sleep(intervalMs); continue; }
            var view = new Poe2Live.StrongboxView(rc.Right - rc.Left, rc.Bottom - rc.Top, cp.X, cp.Y);
            var scan = live.ScanHoveredStrongbox(igs, rules, stage, view);
            counts[scan.State] = counts.GetValueOrDefault(scan.State) + 1;
            var boxText = scan.BoxScreen is { } b ? $"box=({b.X:F0},{b.Y:F0})" : "box=n/a";
            Console.WriteLine($"[{i,3}] {scan.State,-18} entity=0x{scan.Entity:X} cursor=({cp.X},{cp.Y}) {boxText} win={view.Width}x{view.Height} visited={scan.Visited} {scan.ElapsedMs} ms");
            foreach (var l in scan.Labels)
                Console.WriteLine($"        {(l.Chosen ? '*' : ' ')} \"{l.Name}\" packs={l.RarePacks} rarity={l.RarityPercent}% effectiveness={l.EffectivenessPercent}% rect=({l.X:F0},{l.Y:F0},{l.W:F0}x{l.H:F0}) dist={l.Distance:F0} cursorInside={l.HasCursor}"
                    + (scan.BoxScreen is { } bp ? $" dx={l.X + l.W / 2f - bp.X:F0} dyBottom={l.Y + l.H - bp.Y:F0}" : ""));
            Thread.Sleep(intervalMs);
        }

        Console.WriteLine("\nSummary: " + string.Join(", ", counts.Select(kv => $"{kv.Key}={kv.Value}")));
        if (counts.GetValueOrDefault(Poe2Live.StrongboxModState.NotHoveringStrongbox) == samples)
            Console.WriteLine("Never saw a strongbox under the cursor: check the hover chain and that the box metadata contains \"StrongBoxes\".");
        if (counts.GetValueOrDefault(Poe2Live.StrongboxModState.NoLabelText) > 0)
            Console.WriteLine("Strongbox hovered but no label text: run --ui-text --text Guarded while hovering.");
        if (counts.GetValueOrDefault(Poe2Live.StrongboxModState.LabelNotMatched) > 0)
            Console.WriteLine("Labels visible but none matched the box: check the box=(x,y) point against the label rects above.");
        return 0;
    }
}
