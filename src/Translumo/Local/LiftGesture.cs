using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
namespace Translumo.Local;

/// <summary>
/// Holding the right mouse button over the page lifts the translation sheet; releasing lays it back.
/// With Shift held it backlights the sheet instead, so the page shows through the translation.
/// A short right-click is passed on unchanged, so the browser's own menu still works.
/// </summary>
internal sealed class LiftGesture : IDisposable
{
    internal static int HoldMilliseconds { get; set; } = 250;
    private const int WhMouseLl = 14, WmRightDown = 0x0204, WmRightUp = 0x0205, WmQuit = 0x0012;
    private const uint Injected = 0x1, GaRoot = 2, RightDown = 0x0008, RightUp = 0x0010;
    private const int Idle = 0, Pressed = 1, Lifted = 2, Backlit = 3;

    private readonly nint _overlay, _controls, _target;
    private readonly Dispatcher _dispatcher;
    private readonly Action<bool> _lift, _backlight;
    private readonly HookProc _callback;   // held in a field: Windows keeps calling it after the constructor returns
    private readonly Timer _hold;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _started = new();
    private uint _threadId;
    private int _state;

    internal LiftGesture(nint overlay, nint controls, nint target, Dispatcher dispatcher, Action<bool> lift, Action<bool> backlight)
    {
        (_overlay, _controls, _target, _dispatcher, _lift, _backlight) = (overlay, controls, target, dispatcher, lift, backlight);
        _callback = Hook;
        _hold = new Timer(_ =>
        {
            int mode = Shift() ? Backlit : Lifted;
            if (Interlocked.CompareExchange(ref _state, mode, Pressed) == Pressed) Post(mode, true);
        });
        // The hook runs on its own thread: a busy window thread must never delay the mouse for the whole desktop.
        _thread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            nint hook = SetWindowsHookEx(WhMouseLl, _callback, GetModuleHandle(null), 0);
            _started.Set();
            while (GetMessage(out _, 0, 0, 0) > 0) { }
            if (hook != 0) UnhookWindowsHookEx(hook);
        }) { IsBackground = true, Name = "Lift gesture" };
        _thread.Start();
        _started.Wait();
    }

    /// <summary>What to do with a right-button event: true swallows it. Separate from the hook so it can be checked without a mouse.</summary>
    internal bool Handle(bool down, bool scoped)
    {
        if (down)
        {
            if (!scoped || Interlocked.CompareExchange(ref _state, Pressed, Idle) != Idle) return false;
            _hold.Change(HoldMilliseconds, Timeout.Infinite);
            return true;
        }
        int was = Interlocked.Exchange(ref _state, Idle);
        if (was == Idle) return false;
        _hold.Change(Timeout.Infinite, Timeout.Infinite);
        if (was == Pressed) Replay();
        else Post(was, false);
        return true;
    }

    internal Action Replay { get; init; } = () => Task.Run(() =>
    {
        var click = new[] { new Input { Type = 0, Flags = RightDown }, new Input { Type = 0, Flags = RightUp } };
        SendInput(2, click, Marshal.SizeOf<Input>());
    });

    internal Func<bool> Shift { get; init; } = () => GetAsyncKeyState(0x10) < 0;

    private void Post(int mode, bool on) => _dispatcher.BeginInvoke(() => (mode == Backlit ? _backlight : _lift)(on));

    private nint Hook(int code, nint message, nint data)
    {
        int kind = (int)message;
        if (code >= 0 && (kind == WmRightDown || kind == WmRightUp))
        {
            var mouse = Marshal.PtrToStructure<MouseHook>(data);
            // Our own replayed click carries the injected flag and must reach the browser.
            if ((mouse.Flags & Injected) == 0 && Handle(kind == WmRightDown, kind == WmRightDown && Scoped(mouse.Point))) return 1;
        }
        return CallNextHookEx(0, code, message, data);
    }

    // Only over the page being read, and only while captions are showing.
    private bool Scoped(Point point)
    {
        if (!IsWindowVisible(_overlay)) return false;
        nint root = GetAncestor(WindowFromPoint(point), GaRoot);
        return root != 0 && root != _controls && (_target == 0 || root == GetAncestor(_target, GaRoot));
    }

    public void Dispose()
    {
        PostThreadMessage(_threadId, WmQuit, 0, 0);
        _thread.Join(500);
        _hold.Dispose();
        if (Interlocked.Exchange(ref _state, Idle) is var was && was > Pressed) Post(was, false);
    }

    private delegate nint HookProc(int code, nint message, nint data);
    [StructLayout(LayoutKind.Sequential)] private struct Point { internal int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseHook { internal Point Point; internal uint Data, Flags, Time; internal nint Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct Message { internal nint Window; internal uint Id; internal nint W, L; internal uint Time; internal Point Point; }
    [StructLayout(LayoutKind.Sequential)] private struct Input { internal uint Type, Pad; internal int X, Y; internal uint Data, Flags, Time; internal nint Extra; }

    [DllImport("user32.dll")] private static extern nint SetWindowsHookEx(int kind, HookProc callback, nint module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("user32.dll")] private static extern int GetMessage(out Message message, nint window, uint first, uint last);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, int message, nint w, nint l);
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint kind);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
}
