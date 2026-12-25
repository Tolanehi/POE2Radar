using System.Runtime.InteropServices;

namespace POE2Radar.Overlay.Input;

/// <summary>
/// Swallows physical left-button clicks while armed. A WH_MOUSE_LL hook lives in THIS process (the
/// overlay), on its own message-pump thread; nothing is injected into the game. Arming carries a
/// deadline, so a stalled scanner stops blocking on its own once the deadline passes.
/// The hook callback only reads a deadline and the foreground window: no memory reads, no I/O.
/// </summary>
internal sealed unsafe class MouseClickGuard : IDisposable
{
    private const int WH_MOUSE_LL = 14;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_QUIT = 0x0012;
    private const uint LLMHF_INJECTED = 0x01;

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public int X, Y;
        public uint MouseData, Flags, Time;
        public nint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint Hwnd;
        public uint Message;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public int X, Y;
    }

    private delegate nint HookProc(int nCode, nuint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookExW(int idHook, HookProc lpfn, nint hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hhk);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hhk, int nCode, nuint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG msg, nint hWnd, uint min, uint max);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessageW(uint idThread, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? name);

    private readonly Func<nint> _gameWindow;
    private readonly HookProc _proc;                 // field: the delegate must outlive the hook
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new(false);
    private long _blockUntil;                        // Environment.TickCount64 deadline
    private bool _swallowing;                        // hook thread only: a DOWN was eaten, so eat its UP
    private long _blocked;
    private volatile bool _installed;
    private uint _threadId;
    private nint _hook;
    private bool _disposed;

    public MouseClickGuard(Func<nint> gameWindow)
    {
        _gameWindow = gameWindow;
        _proc = Hook;
        _thread = new Thread(Pump) { IsBackground = true, Name = "MouseClickGuard" };
    }

    public bool Installed => _installed;
    public long BlockedClicks => Interlocked.Read(ref _blocked);

    /// <summary>Installs the hook. False when Windows refused it; nothing is left running in that case.</summary>
    public bool Start()
    {
        _thread.Start();
        return _ready.Wait(3000) && _installed;
    }

    public void Arm(int ttlMs) => Volatile.Write(ref _blockUntil, Environment.TickCount64 + ttlMs);

    public void Disarm() => Volatile.Write(ref _blockUntil, 0);

    private void Pump()
    {
        _threadId = GetCurrentThreadId();
        try
        {
            _hook = SetWindowsHookExW(WH_MOUSE_LL, _proc, GetModuleHandleW(null), 0);
            _installed = _hook != 0;
            if (!_installed)
                Console.Error.WriteLine($"MouseClickGuard: SetWindowsHookEx failed (Win32 {Marshal.GetLastWin32Error()}).");
        }
        finally { _ready.Set(); }
        if (!_installed) return;

        try { while (GetMessageW(out _, 0, 0, 0) > 0) { } }
        finally
        {
            UnhookWindowsHookEx(_hook);
            _hook = 0;
            _installed = false;
        }
    }

    private nint Hook(int nCode, nuint wParam, nint lParam)
    {
        try
        {
            if (nCode >= 0 && (wParam == WM_LBUTTONDOWN || wParam == WM_LBUTTONUP) &&
                (((MSLLHOOKSTRUCT*)lParam)->Flags & LLMHF_INJECTED) == 0 &&
                Swallow(wParam == WM_LBUTTONDOWN))
                return 1;
        }
        catch
        {
            // Never let an exception cross into the hook chain: let the event through.
        }
        return CallNextHookEx(0, nCode, wParam, lParam);
    }

    private bool Swallow(bool down)
    {
        if (down)
        {
            _swallowing = IsBlocking();
            if (_swallowing) Interlocked.Increment(ref _blocked);
            return _swallowing;
        }
        // A press that was let through always gets its release, so a button never sticks down.
        if (!_swallowing) return false;
        _swallowing = false;
        return true;
    }

    private bool IsBlocking()
    {
        if (Environment.TickCount64 >= Volatile.Read(ref _blockUntil)) return false;
        var game = _gameWindow();
        return game != 0 && GetForegroundWindow() == game;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Disarm();
        if (_thread.IsAlive)
        {
            // The pump's message queue exists once the hook call returned; retry briefly in case Dispose races it.
            for (var i = 0; i < 50 && !PostThreadMessageW(_threadId, WM_QUIT, 0, 0); i++) Thread.Sleep(10);
            _thread.Join(1500);
        }
        _ready.Dispose();
    }
}
