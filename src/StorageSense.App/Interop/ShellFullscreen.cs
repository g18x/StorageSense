using System.Runtime.InteropServices;

namespace StorageSense.App;

/// <summary>
/// Talks to the shell so a borderless window that covers the monitor can ask the
/// taskbar to step aside, the same signal games and video players send.
/// </summary>
internal static class ShellFullscreen
{
    private const uint MonitorDefaultToNearest = 2;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
    }

    [ComImport]
    [Guid("56FDF344-FD6D-11d0-958A-006097C9A090")]
    [ClassInterface(ClassInterfaceType.None)]
    private class TaskbarList
    {
    }

    [ComImport]
    [Guid("602D4995-B13A-429b-A66E-1935E44F4317")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList2
    {
        void HrInit();
        void AddTab(IntPtr hwnd);
        void DeleteTab(IntPtr hwnd);
        void ActivateTab(IntPtr hwnd);
        void SetActiveAlt(IntPtr hwnd);
        void MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(
        IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    private static ITaskbarList2? _taskbar;

    public static void FillMonitor(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info)) return;
        var area = info.Monitor;
        SetWindowPos(hwnd, IntPtr.Zero, area.Left, area.Top,
            area.Right - area.Left, area.Bottom - area.Top,
            SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
    }

    public static void Mark(IntPtr hwnd, bool fullscreen)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            if (_taskbar is null)
            {
                var list = (ITaskbarList2)new TaskbarList();
                list.HrInit();
                _taskbar = list;
            }
            _taskbar.MarkFullscreenWindow(hwnd, fullscreen);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or EntryPointNotFoundException)
        {
            // Older shells simply keep the taskbar visible; the window still fills the monitor.
        }
    }
}
