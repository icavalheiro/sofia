using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Sofia.Server.Infrastructure;

/// <summary>
/// Brings a window Sofia started to the foreground. Playwright's <c>BringToFront</c> only activates the *tab* inside
/// the browser; the OS window itself has to be restored (when minimized) and raised, or the page stays hidden and the
/// user never sees the window. Best effort and Windows-only (elsewhere the window manager decides).
/// </summary>
public static class WindowFocus
{
    private const int SwRestore = 9;

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int command);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);

    /// <summary>Restores and focuses the process' main window; does nothing when it has none (headless) or is gone.</summary>
    public static void TryFocus(Process? process)
    {
        if (process is null || !OperatingSystem.IsWindows()) return;
        try
        {
            if (process.HasExited) return;
            var handle = process.MainWindowHandle;
            for (var attempt = 0; attempt < 10 && handle == IntPtr.Zero; attempt++)
            {
                Thread.Sleep(100);
                process.Refresh();
                handle = process.MainWindowHandle;
            }
            if (handle != IntPtr.Zero) TryForeground(handle);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // The window is gone or Windows refused the focus change; the caller does not depend on it.
        }
    }

    /// <summary>
    /// Restores (when minimized) and foregrounds a top-level window. Windows refuses <c>SetForegroundWindow</c> from a
    /// background process, so when the direct call does not take, the current thread temporarily joins the foreground
    /// thread's input queue and taps ALT — the same workaround window capture uses. Best effort and Windows-only.
    /// </summary>
    public static void TryForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !OperatingSystem.IsWindows()) return;
        try
        {
            if (IsIconic(hwnd)) ShowWindow(hwnd, SwRestore);
            SetForegroundWindow(hwnd);
            if (GetForegroundWindow() == hwnd) return;

            var foreground = GetForegroundWindow();
            var current = GetCurrentThreadId();
            var foregroundThread = foreground == IntPtr.Zero ? 0 : GetWindowThreadProcessId(foreground, out _);
            var attached = foregroundThread != 0 && foregroundThread != current && AttachThreadInput(current, foregroundThread, true);
            try
            {
                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);
                if (GetForegroundWindow() != hwnd)
                {
                    keybd_event(0x12, 0, 0, UIntPtr.Zero);       // ALT down
                    keybd_event(0x12, 0, 0x0002, UIntPtr.Zero);  // ALT up
                    SetForegroundWindow(hwnd);
                }
            }
            finally
            {
                if (attached) AttachThreadInput(current, foregroundThread, false);
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Windows refused or the window vanished; focusing is best effort.
        }
    }
}
