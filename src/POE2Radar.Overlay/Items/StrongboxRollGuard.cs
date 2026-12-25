using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using POE2Radar.Core;
using POE2Radar.Core.Game;
using POE2Radar.Overlay.Config;
using POE2Radar.Overlay.Input;
using State = POE2Radar.Core.Game.Poe2Live.StrongboxModState;

namespace POE2Radar.Overlay.Items;

/// <summary>
/// Strongbox roll guard. A dedicated thread, with its own reader stack over the shared process handle,
/// checks the hovered strongbox's tooltip. While the target mod line is present it keeps
/// <see cref="MouseClickGuard"/> armed; when the line is gone, or the cursor leaves the box, it disarms.
/// Unknown states (tooltip missing, UI walk incomplete) never newly arm the guard; an existing arming
/// simply runs out after <see cref="BlockTtlMs"/>, so a one-frame tooltip flicker does not drop a hit.
/// </summary>
internal sealed class StrongboxRollGuard : IDisposable
{
    private const int TickMs = 15;
    private const int BlockTtlMs = 400;
    private const uint MbIconAsterisk = 0x40;

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool MessageBeep(uint type);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point p);

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(nint hWnd, ref Point p);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint hWnd, out Rect r);

    private readonly Poe2Live _reader;
    private readonly MouseClickGuard _clicks;
    private readonly StrongboxGuardSettings _settings;
    private readonly Func<nint> _gameWindow;
    private readonly CancellationTokenSource _stop = new();
    private readonly Thread _thread;
    private volatile bool _enabled;
    private volatile int _stage;
    private string _lastKey = string.Empty;
    private string _compiledFor = string.Empty;
    private Regex _rareRule = StrongboxModMatcher.Compile(null);
    private Regex _rarityRule = StrongboxModMatcher.Compile(null, StrongboxModMatcher.DefaultRarityPattern);
    private Regex _effectRule = StrongboxModMatcher.Compile(null, StrongboxModMatcher.DefaultEffectivenessPattern);
    private long _nextErrorLog;
    private StrongboxStage _scanStage = StrongboxStage.Rarity;   // scan-thread only; labels the report

    public static StrongboxRollGuard? TryStart(ProcessHandle process, nint gameStateSlot,
        StrongboxGuardSettings settings, Func<nint> gameWindow)
    {
        var clicks = new MouseClickGuard(gameWindow);
        if (!clicks.Start())
        {
            clicks.Dispose();
            Console.Error.WriteLine("Strongbox guard: mouse hook unavailable, feature disabled.");
            return null;
        }
        return new StrongboxRollGuard(process, gameStateSlot, settings, gameWindow, clicks);
    }

    private StrongboxRollGuard(ProcessHandle process, nint gameStateSlot, StrongboxGuardSettings settings,
        Func<nint> gameWindow, MouseClickGuard clicks)
    {
        _reader = new Poe2Live(new MemoryReader(process), gameStateSlot);
        _settings = settings;
        _gameWindow = gameWindow;
        _clicks = clicks;
        _enabled = settings.Enabled;
        _stage = settings.Stage;
        _thread = new Thread(Run) { IsBackground = true, Name = "StrongboxRollGuard" };
        _thread.Start();
    }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            if (!value) _clicks.Disarm();
        }
    }

    /// <summary>Which mod the guard protects. Changing it re-evaluates on the next scan.</summary>
    public StrongboxStage Stage
    {
        get => (StrongboxStage)_stage;
        set => _stage = (int)value;
    }

    public static string StageLabel(StrongboxStage stage) =>
        stage == StrongboxStage.Rarity ? "stage 1: Strongbox Monsters rarity + effectiveness" : "stage 2: rare monster packs";

    public long BlockedClicks => _clicks.BlockedClicks;

    private void Run()
    {
        var ct = _stop.Token;
        while (!ct.IsCancellationRequested)
        {
            try { Tick(ct); }
            catch (Exception ex)
            {
                var now = Environment.TickCount64;
                if (now >= _nextErrorLog)
                {
                    _nextErrorLog = now + 5000;
                    Console.Error.WriteLine($"Strongbox guard read failed: {ex.Message}");
                }
            }
            ct.WaitHandle.WaitOne(TickMs);
        }
    }

    private void Tick(CancellationToken ct)
    {
        var game = _gameWindow();
        if (!_enabled || game == 0 || GetForegroundWindow() != game ||
            !_reader.TryResolve(out var inGameState, out _, out _))
        {
            _clicks.Disarm();
            _lastKey = string.Empty;
            return;
        }
        if (!TryReadView(game, out var view))
        {
            _clicks.Disarm();
            return;
        }

        var compiledKey = _settings.Pattern + "\n" + _settings.RarityPattern + "\n" + _settings.EffectivenessPattern;
        if (!string.Equals(_compiledFor, compiledKey, StringComparison.Ordinal))
        {
            _rareRule = StrongboxModMatcher.Compile(_settings.Pattern);
            _rarityRule = StrongboxModMatcher.Compile(_settings.RarityPattern, StrongboxModMatcher.DefaultRarityPattern);
            _effectRule = StrongboxModMatcher.Compile(_settings.EffectivenessPattern, StrongboxModMatcher.DefaultEffectivenessPattern);
            _compiledFor = compiledKey;
        }

        var stage = Stage;
        var rules = new StrongboxRules(_rareRule, _settings.MinRarePacks, _rarityRule, _settings.MinRarityPercent,
            _effectRule, _settings.MinEffectivenessPercent);
        var scan = _reader.ScanHoveredStrongbox(inGameState, rules, stage, view, ct);
        _scanStage = stage;
        switch (scan.State)
        {
            case State.ModPresent:
                _clicks.Arm(BlockTtlMs);
                break;
            case State.NotHoveringStrongbox:
            case State.ModAbsent:
                _clicks.Disarm();
                break;
            // NoLabelText / LabelNotMatched / Unreadable: leave any existing arming to expire on its own.
        }
        Report(scan);
    }

    private static bool TryReadView(nint game, out Poe2Live.StrongboxView view)
    {
        view = default;
        if (!GetClientRect(game, out var rc) || rc.Right <= rc.Left || rc.Bottom <= rc.Top) return false;
        if (!GetCursorPos(out var p)) return false;
        if (!ScreenToClient(game, ref p)) return false;
        view = new Poe2Live.StrongboxView(rc.Right - rc.Left, rc.Bottom - rc.Top, p.X, p.Y);
        return true;
    }

    private void Report(in Poe2Live.StrongboxScan scan)
    {
        var key = scan.State == State.NotHoveringStrongbox ? string.Empty : $"{scan.State}|{scan.ChosenName}|{_scanStage}";
        if (key == _lastKey) return;
        _lastKey = key;
        var dist = 0f;
        foreach (var l in scan.Labels) if (l.Chosen) dist = l.Distance;
        var minText = _scanStage == StrongboxStage.Rarity ? $"min {_settings.MinRarityPercent}% / {_settings.MinEffectivenessPercent}%" : $"min {_settings.MinRarePacks} packs";
        var info = $"[{StageLabel(_scanStage)}, {minText}] rarity={scan.RarityPercent}% effectiveness={scan.EffectivenessPercent}% rare packs={scan.RarePacks}, labels={scan.Labels.Count}, " +
                   $"dist={dist:F0}px, scan {scan.ElapsedMs} ms, {scan.Visited} elements";
        switch (scan.State)
        {
            case State.ModPresent:
                Console.WriteLine($"\n[strongbox] '{scan.ChosenName}' shows the target mod: left clicks blocked. " +
                                  $"Switch the stage or toggle the guard to continue. {info}");
                MessageBeep(MbIconAsterisk);
                break;
            case State.ModAbsent:
                Console.WriteLine($"\n[strongbox] '{scan.ChosenName}' has no target mod: clicks pass through. {info}");
                break;
            case State.LabelNotMatched:
                Console.WriteLine($"\n[strongbox] strongbox labels are visible but none matched the hovered box: NOT blocking. {info}");
                break;
            case State.NoLabelText:
                Console.WriteLine("\n[strongbox] strongbox hovered but no strongbox label text found: NOT blocking. " +
                                  "Run Research --strongbox, then --ui-text --text Guarded.");
                break;
            case State.Unreadable:
                Console.WriteLine($"\n[strongbox] UI walk incomplete ({scan.Visited} elements, {scan.ElapsedMs} ms): NOT newly blocking.");
                break;
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _thread.Join(1500);
        _clicks.Dispose();   // after the scanner stops, so nothing re-arms a released hook
        _stop.Dispose();
    }
}
