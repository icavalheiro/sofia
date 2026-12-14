using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Sofia.Server.Infrastructure;

/// <summary>One visible top-level OS window as reported by the native adapter.</summary>
public sealed record NativeWindowInfo(
    string Id, string Title, int Pid, string Process, string Exe,
    int X, int Y, int Width, int Height, bool Minimized);

/// <summary>Enumerates native windows and captures one of them as PNG bytes.</summary>
public interface IWindowCapture
{
    bool IsSupported { get; }
    IReadOnlyList<NativeWindowInfo> List();
    /// <summary>Brings the window to the foreground and captures its screen rectangle as PNG.</summary>
    byte[] Capture(NativeWindowInfo window);
}

/// <summary>Factory: the Win32 adapter is the only implementation for now; other OSes degrade gracefully.</summary>
public static class WindowCapture
{
    public static IWindowCapture Create() => OperatingSystem.IsWindows() ? new Win32WindowCapture() : new UnsupportedWindowCapture();
}

/// <summary>Used off Windows so the tool reports a clear limitation instead of throwing from P/Invoke.</summary>
public sealed class UnsupportedWindowCapture : IWindowCapture
{
    public bool IsSupported => false;
    public IReadOnlyList<NativeWindowInfo> List() => [];
    public byte[] Capture(NativeWindowInfo window) => throw new PlatformNotSupportedException("Native window capture is only implemented on Windows.");
}

/// <summary>
/// Enumerates visible windows with EnumWindows and captures the foreground window's rectangle from the screen DC
/// (BitBlt). Foreground-then-crop is deliberate: PrintWindow returns black pixels for GPU-composed windows such as
/// Chrome, while a screen copy shows exactly what the user sees at the cost of stealing focus.
/// </summary>
public sealed class Win32WindowCapture : IWindowCapture
{
    public bool IsSupported => true;

    private const int DwmwaExtendedFrameBounds = 9;
    private const int DwmwaCloaked = 14;
    private const int SwRestore = 9;
    private const uint SrcCopy = 0x00CC0020;
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hwnd);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dest, int x, int y, int width, int height, IntPtr source, int srcX, int srcY, uint operation);
    [DllImport("gdi32.dll")] private static extern bool GetDIBits(IntPtr dc, IntPtr bitmap, uint start, uint count, byte[] bits, ref BitmapInfo info, uint usage);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] private static extern int DwmGetRect(IntPtr hwnd, int attribute, out Rect value, int size);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] private static extern int DwmGetInt(IntPtr hwnd, int attribute, out int value, int size);

    private static readonly IntPtr PerMonitorAwareV2 = new(-4);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ColorsUsed;
        public uint ColorsImportant;
    }

    public IReadOnlyList<NativeWindowInfo> List()
    {
        var found = new List<NativeWindowInfo>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            var title = Title(hwnd);
            if (title.Length == 0) return true;
            if (IsCloaked(hwnd)) return true;
            var bounds = Bounds(hwnd);
            if (bounds.Width <= 0 || bounds.Height <= 0) return true;
            GetWindowThreadProcessId(hwnd, out var pid);
            found.Add(new NativeWindowInfo(
                hwnd.ToInt64().ToString(CultureInfo.InvariantCulture), title, (int)pid, ProcessName((int)pid), ExePath((int)pid),
                bounds.X, bounds.Y, bounds.Width, bounds.Height, IsIconic(hwnd)));
            return true;
        }, IntPtr.Zero);
        return found.OrderBy(w => w.Title, StringComparer.OrdinalIgnoreCase).ThenBy(w => w.Id).ToList();
    }

    public byte[] Capture(NativeWindowInfo window)
    {
        if (!long.TryParse(window.Id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var handle))
            throw new InvalidOperationException($"'{window.Id}' is not a window id from `screen list`.");
        var hwnd = new IntPtr(handle);
        if (!IsWindow(hwnd)) throw new InvalidOperationException($"Window {window.Id} no longer exists; call `list` again.");

        if (IsIconic(hwnd)) ShowWindow(hwnd, SwRestore);
        TryForeground(hwnd);
        for (var attempt = 0; attempt < 20 && GetForegroundWindow() != hwnd; attempt++) Thread.Sleep(50);
        if (GetForegroundWindow() != hwnd)
            throw new InvalidOperationException($"Window '{window.Title}' ({window.Id}) did not come to the foreground; click it and retry.");
        // Give the compositor a moment to repaint after the focus change.
        Thread.Sleep(150);

        var previousDpi = IntPtr.Zero;
        var dpiChanged = false;
        IntPtr screenDc = IntPtr.Zero, memoryDc = IntPtr.Zero, bitmap = IntPtr.Zero, oldBitmap = IntPtr.Zero;
        try
        {
            try { previousDpi = SetThreadDpiAwarenessContext(PerMonitorAwareV2); dpiChanged = true; }
            catch (DllNotFoundException) { } // Pre-Windows 10 Creators Update: coordinates stay in system DPI.
            catch (EntryPointNotFoundException) { }

            var (x, y, width, height) = ClippedToScreen(Bounds(hwnd));
            if (width <= 0 || height <= 0) throw new InvalidOperationException($"Window '{window.Title}' is outside the visible desktop.");

            screenDc = GetDC(IntPtr.Zero);
            memoryDc = CreateCompatibleDC(screenDc);
            bitmap = CreateCompatibleBitmap(screenDc, width, height);
            oldBitmap = SelectObject(memoryDc, bitmap);
            if (bitmap == IntPtr.Zero || !BitBlt(memoryDc, 0, 0, width, height, screenDc, x, y, SrcCopy))
                throw new InvalidOperationException("The screen could not be captured; check that the session has an interactive desktop.");

            var info = new BitmapInfo { Size = (uint)Marshal.SizeOf<BitmapInfo>(), Width = width, Height = height, Planes = 1, BitCount = 32 };
            var pixels = new byte[width * height * 4];
            if (!GetDIBits(memoryDc, bitmap, 0, (uint)height, pixels, ref info, 0))
                throw new InvalidOperationException("The captured window could not be read.");
            return PngEncoder.EncodeBgra(width, height, pixels);
        }
        finally
        {
            if (oldBitmap != IntPtr.Zero) SelectObject(memoryDc, oldBitmap);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (memoryDc != IntPtr.Zero) DeleteDC(memoryDc);
            if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
            if (dpiChanged) SetThreadDpiAwarenessContext(previousDpi);
        }
    }

    /// <summary>
    /// Windows refuses SetForegroundWindow from a background process. Temporarily sharing the foreground thread's
    /// input queue and tapping ALT lets the target window come forward; both are best effort and always undone.
    /// </summary>
    private static void TryForeground(IntPtr hwnd)
    {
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

    private static string Title(IntPtr hwnd)
    {
        var text = new StringBuilder(512);
        var length = GetWindowText(hwnd, text, text.Capacity);
        return length > 0 ? text.ToString(0, Math.Min(length, 200)) : "";
    }

    private static (int X, int Y, int Width, int Height) Bounds(IntPtr hwnd)
    {
        Rect rect;
        try
        {
            // DWM's extended frame bounds exclude the invisible resize borders included in GetWindowRect on Windows 10+.
            if (DwmGetRect(hwnd, DwmwaExtendedFrameBounds, out rect, Marshal.SizeOf<Rect>()) == 0 && rect.Right > rect.Left && rect.Bottom > rect.Top)
                return (rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        return GetWindowRect(hwnd, out rect) ? (rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top) : (0, 0, 0, 0);
    }

    private static bool IsCloaked(IntPtr hwnd)
    {
        try { return DwmGetInt(hwnd, DwmwaCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0; }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    private static (int X, int Y, int Width, int Height) ClippedToScreen((int X, int Y, int Width, int Height) bounds)
    {
        var vx = GetSystemMetrics(SmXVirtualScreen);
        var vy = GetSystemMetrics(SmYVirtualScreen);
        var vw = GetSystemMetrics(SmCxVirtualScreen);
        var vh = GetSystemMetrics(SmCyVirtualScreen);
        var x = Math.Max(bounds.X, vx);
        var y = Math.Max(bounds.Y, vy);
        var right = Math.Min(bounds.X + bounds.Width, vx + vw);
        var bottom = Math.Min(bounds.Y + bounds.Height, vy + vh);
        return (x, y, Math.Max(0, right - x), Math.Max(0, bottom - y));
    }

    private static string ProcessName(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return p.ProcessName; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return ""; }
    }

    private static string ExePath(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.MainModule?.FileName ?? "";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return ""; }
    }
}
