using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using FormsControl = System.Windows.Forms.Control;

namespace ExHyperV.Tools;

// mstscax takes input on a separate thread before the WPF keyboard events.
// Repair Mod3 before the first Ctrl goes to mstscax. Calling SendKeys after
// Ctrl is down can release it in the middle of the shortcut.
internal sealed class XrdpModifierGuard : IDisposable
{
    private const int WH_KEYBOARD_LL = 13, WM_KEYDOWN = 0x0100;
    private readonly System.Windows.Window owner;
    private readonly FormsControl target;
    private readonly Action release;
    private readonly HookProc callback;
    private IntPtr hook;

    internal XrdpModifierGuard(System.Windows.Window owner, FormsControl target, Action release)
    {
        this.owner = owner;
        this.target = target;
        this.release = release;
        callback = BeforeKey;
        owner.Activated += Activate;
        owner.Deactivated += Deactivate;
        if (owner.IsActive) Activate(null, EventArgs.Empty);
    }

    private void Activate(object? sender, EventArgs e)
    {
        if (hook != IntPtr.Zero) return;
        hook = SetWindowsHookExW(WH_KEYBOARD_LL, callback, IntPtr.Zero, 0);
        if (hook == IntPtr.Zero)
            Services.AutoConnectLog.Write($"xrdp modifier guard unavailable: {Marshal.GetLastWin32Error()}");
    }

    private void Deactivate(object? sender, EventArgs e)
    {
        if (hook == IntPtr.Zero) return;
        UnhookWindowsHookEx(hook);
        hook = IntPtr.Zero;
    }

    public void Dispose()
    {
        owner.Activated -= Activate;
        owner.Deactivated -= Deactivate;
        Deactivate(null, EventArgs.Empty);
    }

    private IntPtr BeforeKey(int code, IntPtr message, IntPtr data)
    {
        try
        {
            // Never consume the key. The RDP child window, not a toolbar or
            // another VM, must own focus for the repair to reach the guest.
            if (code == 0 && message == WM_KEYDOWN && hook != IntPtr.Zero &&
                IsInitialControl((Keys)Marshal.ReadInt32(data), Down) &&
                owner.IsActive && target.ContainsFocus)
                release();
        }
        catch (Exception ex) { Debug.WriteLine($"xrdp modifier release failed: {ex.HResult:X8}"); }
        return CallNextHookEx(IntPtr.Zero, code, message, data);
    }

    // The low-level callback runs before Windows updates the async key state.
    // Skip repeats and existing chords so SendKeys cannot disturb held modifiers.
    internal static bool IsInitialControl(Keys key, Func<Keys, bool> down) =>
        key is Keys.LControlKey or Keys.RControlKey &&
        !down(Keys.ControlKey) && !down(Keys.Menu) && !down(Keys.ShiftKey) &&
        !down(Keys.LWin) && !down(Keys.RWin);

    private static bool Down(Keys key) => GetAsyncKeyState((int)key) < 0;

    private delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int kind, HookProc callback, IntPtr module, uint thread);
    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
}
