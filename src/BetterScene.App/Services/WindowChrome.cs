using System.Runtime.InteropServices;
using BetterScene.Core;
using BetterScene.Core.Displays;

namespace BetterScene.App.Services;

internal static class WindowChrome
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_APPWINDOW = 0x00040000;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    private const uint WM_NCCALCSIZE = 0x0083;
    private const uint WM_DPICHANGED = 0x02E0;
    private const uint WM_POWERBROADCAST = 0x0218;
    private const uint PBT_APMSUSPEND = 0x0004;
    private const uint PBT_APMRESUMEAUTOMATIC = 0x0012;
    private const uint PBT_APMRESUMESUSPEND = 0x0007;
    private const uint LWA_ALPHA = 0x00000002;
    private const int MONITOR_DEFAULTTONEAREST = 2;

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr HWND_TOP = IntPtr.Zero;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOSENDCHANGING = 0x0400;

    private static SUBCLASSPROC? _subclassProc;
    private static SUBCLASSPROC? _powerSubclassProc;

    public static void SetToolWindow(IntPtr hwnd)
    {
        int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
        ex |= WS_EX_TOOLWINDOW;
        ex &= ~WS_EX_APPWINDOW;
        SetWindowLong(hwnd, GWL_EXSTYLE, ex);
    }

    public static void SetClickThrough(IntPtr hwnd)
    {
        int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
        ex |= WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE;
        ex &= ~WS_EX_APPWINDOW;
        // WS_EX_LAYERED 与 SystemBackdrop（Mica/亚克力）互斥，必须确保移除。
        ex &= ~WS_EX_LAYERED;
        SetWindowLong(hwnd, GWL_EXSTYLE, ex);
    }

    /// <summary>
    /// OSD 窗口样式：工具窗口，不穿透、不分层、不置 NOACTIVATE。
    /// WinUI 3 对带 NOACTIVATE 的窗口不派发 XAML 指针事件，
    /// 所以要交互就必须去掉；"不抢焦点"改由 ShowWindow(SW_SHOWNOACTIVATE) 保证。
    /// </summary>
    public static void SetOverlay(IntPtr hwnd)
    {
        int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
        ex |= WS_EX_TOOLWINDOW;
        ex &= ~WS_EX_APPWINDOW;
        ex &= ~WS_EX_TRANSPARENT;
        ex &= ~WS_EX_LAYERED;
        ex &= ~WS_EX_NOACTIVATE;
        SetWindowLong(hwnd, GWL_EXSTYLE, ex);
    }

    private const int SW_SHOWNOACTIVATE = 4;

    /// <summary>显示窗口但不抢焦点。</summary>
    public static void ShowNoActivate(IntPtr hwnd)
    {
        _ = ShowWindow(hwnd, SW_SHOWNOACTIVATE);
        SetTopmost(hwnd);
    }

    public static void SetTopmost(IntPtr hwnd)
    {
        _ = SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOSENDCHANGING);
    }

    /// <summary>窗口当前是否处于置顶层。</summary>
    public static bool IsTopmost(IntPtr hwnd)
    {
        int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
        return (ex & WS_EX_TOPMOST) != 0;
    }

    /// <summary>
    /// 重申置顶并调用 SetWindowBand 到系统通知层，确保盖住其他 TOPMOST 窗口。
    /// 仅对已置顶的窗口调用才有意义。
    /// </summary>
    public static void ReassertTopmost(IntPtr hwnd)
    {
        SetTopmost(hwnd);

        // 把窗口提到置顶队列的最前，同时不激活、不移动。
        _ = SetWindowPos(hwnd, HWND_TOP, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOSENDCHANGING);
    }

    public static void PlaceBelowTaskbar(IntPtr hwnd)
    {
        IntPtr taskbar = FindTaskbarForWindow(hwnd);
        if (taskbar == IntPtr.Zero)
        {
            SetTopmost(hwnd);
            return;
        }

        SetTopmost(hwnd);
        _ = SetWindowPos(hwnd, taskbar, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOSENDCHANGING);
    }

    /// <summary>
    /// 每台显示器任务栏窗口的缓存。
    ///
    /// 之前每次调用都 EnumWindows 全量遍历：系统上窗口一多就是 5–30ms，
    /// 而面板展开、收起、拖动、改高度每一条路径都会调到这里，
    /// 全部发生在 UI 线程上，直接体现为展开首帧掉帧。
    ///
    /// <b>缓存里必须带上显示器矩形作为校验位。</b>
    /// 只判 <c>IsWindow</c> 不够：它只能证明句柄还有效，
    /// 不能证明它还是<b>同一块屏</b>的任务栏。显示器热插拔、换位、
    /// 改分辨率之后，显示器句柄可能被复用而矩形已经变了，
    /// 缓存就会永远返回错的那个任务栏，Z 序（压在任务栏下方）跟着错位。
    /// </summary>
    static WindowChrome()
    {
        PowerSuspensionState.Resumed += ClearTaskbarCache;
    }

    public static void ClearTaskbarCache()
    {
        lock (TaskbarCache)
        {
            TaskbarCache.Clear();
        }
    }

    private static readonly Dictionary<IntPtr, (IntPtr Taskbar, RectNative Bounds)> TaskbarCache = new();

    private static IntPtr FindTaskbarForWindow(IntPtr hwnd)
    {
        IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        RectNative bounds = GetMonitorBounds(monitor);

        lock (TaskbarCache)
        {
            if (TaskbarCache.TryGetValue(monitor, out var cached)
                && cached.Taskbar != IntPtr.Zero
                && IsWindow(cached.Taskbar)
                && SameRect(cached.Bounds, bounds))
            {
                return cached.Taskbar;
            }
        }

        IntPtr primary = FindWindowW("Shell_TrayWnd", null);

        IntPtr found = IntPtr.Zero;

        if (primary != IntPtr.Zero && MonitorFromWindow(primary, MONITOR_DEFAULTTONEAREST) == monitor)
        {
            found = primary;
        }
        else
        {
            IntPtr secondary = IntPtr.Zero;
            EnumWindows((candidate, _) =>
            {
                var builder = new System.Text.StringBuilder(64);
                GetClassNameW(candidate, builder, builder.Capacity);
                if (builder.ToString() != "Shell_SecondaryTrayWnd") return true;
                if (MonitorFromWindow(candidate, MONITOR_DEFAULTTONEAREST) != monitor) return true;
                secondary = candidate;
                return false;
            }, IntPtr.Zero);

            found = secondary != IntPtr.Zero ? secondary : primary;
        }

        if (found != IntPtr.Zero)
        {
            lock (TaskbarCache)
            {
                TaskbarCache[monitor] = (found, bounds);
            }
        }

        return found;
    }

    private static bool SameRect(RectNative a, RectNative b) =>
        a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;

    private static RectNative GetMonitorBounds(IntPtr monitor)
    {
        if (monitor == IntPtr.Zero) return default;

        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        return GetMonitorInfoW(monitor, ref info) ? info.rcMonitor : default;
    }

    /// <summary>
    /// 窗口所在显示器当前的刷新率（Hz）。取不到时返回 0。
    ///
    /// 面板滑动动画据此决定出帧率：与刷新率同频，窗口每一步才落在一次刷新上，
    /// 位移均匀；写死 120fps 时在 240Hz 屏上每步跨两个刷新周期，能看到阶梯感。
    /// </summary>
    public static int MonitorRefreshRate(IntPtr hwnd)
    {
        try
        {
            IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (monitor == IntPtr.Zero) return 0;

            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (!GetMonitorInfoEx(monitor, ref info)) return 0;

            var target = new DisplayTarget
            {
                Id = string.Empty,
                GdiName = info.szDevice,
                Description = string.Empty,
            };

            int hz = DisplayModeControl.Read(target)?.RefreshRate ?? 0;
            return hz is >= 24 and <= 500 ? hz : 0;
        }
        catch
        {
            return 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RectNative rcMonitor;
        public RectNative rcWork;
        public int dwFlags;
    }

    /// <summary>带 GDI 设备名的监视器信息，szDevice 形如 \\.\DISPLAY1。</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RectNative rcMonitor;
        public RectNative rcWork;
        public int dwFlags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    public static void SetRoundCorner(IntPtr hwnd)
    {
        int pref = DWMWCP_ROUND;
        _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
    }

    public static void EnsureLayered(IntPtr hwnd)
    {
        int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
        if ((ex & WS_EX_LAYERED) == 0)
        {
            SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_LAYERED);
        }
    }

    public static void SetWindowAlpha(IntPtr hwnd, int alpha)
    {
        _ = SetLayeredWindowAttributes(hwnd, 0, (byte)Math.Clamp(alpha, 0, 255), LWA_ALPHA);
    }

    /// <summary>
    /// 窗口所在显示器 DPI 变化时触发。
    /// OSD 跨屏移动后，XAML 内容按旧 DPI 排的布局会和新窗口尺寸对不上，
    /// 表现为内容被裁掉一截。宿主在这里重新按新 DPI 落位即可。
    /// </summary>
    public static event Action<IntPtr>? DpiChanged;

    public static void RemoveNonClientFrame(IntPtr hwnd)
    {
        _subclassProc ??= SubclassProc;
        _ = SetWindowSubclass(hwnd, _subclassProc, 1, IntPtr.Zero);
    }

    /// <summary>
    /// 只订阅电源与 DPI 通知，<b>不</b>改动窗口的非客户区。
    ///
    /// 必须和 <see cref="RemoveNonClientFrame"/> 用不同的子类过程：
    /// 那个过程会把 WM_NCCALCSIZE 直接返回 0，等于抹掉整个标题栏区域。
    /// 主窗口一旦共享它，DWM 就不再按圆形区域裁剪，圆角消失；
    /// 拖拽区、最小化动画的命中区域也会跟着变形。
    /// </summary>
    public static void TrackPowerAndDpi(IntPtr hwnd)
    {
        _powerSubclassProc ??= PowerSubclassProc;
        _ = SetWindowSubclass(hwnd, _powerSubclassProc, 2, IntPtr.Zero);
    }

    public static void BringToForeground(IntPtr hwnd)
    {
        _ = SetForegroundWindow(hwnd);
        if (GetForegroundWindow() == hwnd) return;

        uint targetThread = GetWindowThreadProcessId(hwnd, IntPtr.Zero);
        uint foregroundThread = GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero);
        if (targetThread == foregroundThread) return;

        _ = AttachThreadInput(foregroundThread, targetThread, true);
        _ = SetForegroundWindow(hwnd);
        _ = AttachThreadInput(foregroundThread, targetThread, false);
    }

    public static Windows.Graphics.RectInt32 GetCurrentRect(IntPtr hwnd)
    {
        if (!GetWindowRect(hwnd, out RectNative rect)) return default;
        return new Windows.Graphics.RectInt32(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
    }

    private static IntPtr SubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint id, IntPtr data)
    {
        if (msg == WM_NCCALCSIZE && wParam != IntPtr.Zero) return IntPtr.Zero;

        if (HandleCommon(hWnd, msg, wParam, lParam, out IntPtr result)) return result;

        return DefSubclassProc(hWnd, msg, wParam, lParam);
    }

    /// <summary>
    /// 主窗口用的子类过程：只处理电源与 DPI，非客户区交还给默认实现。
    ///
    /// 主窗口保持系统原生的非客户区，DWM 才能继续画圆角、
    /// 也才能保留系统提供的拖拽与最小化动画。
    /// </summary>
    private static IntPtr PowerSubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint id, IntPtr data)
    {
        if (HandleCommon(hWnd, msg, wParam, lParam, out IntPtr result)) return result;

        return DefSubclassProc(hWnd, msg, wParam, lParam);
    }

    /// <summary>两个子类过程共用的通知处理。返回 true 表示已经给出结果。</summary>
    private static bool HandleCommon(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, out IntPtr result)
    {
        result = IntPtr.Zero;

        if (msg == WM_DPICHANGED)
        {
            // 先让默认处理跑完（WinUI 内部要据此重算 XAML 的缩放），
            // 再通知宿主按新 DPI 重新落位。
            result = DefSubclassProc(hWnd, msg, wParam, lParam);
            DpiChanged?.Invoke(hWnd);
            return true;
        }

        if (msg == WM_POWERBROADCAST)
        {
            uint powerEvent = (uint)wParam.ToInt64();
            if (powerEvent == PBT_APMSUSPEND)
            {
                PowerSuspensionState.NotifySuspend();
            }
            else if (powerEvent is PBT_APMRESUMEAUTOMATIC or PBT_APMRESUMESUSPEND)
            {
                PowerSuspensionState.NotifyResume();
            }
        }

        return false;
    }

    private delegate IntPtr SUBCLASSPROC(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint id, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct RectNative
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll")]
    private static extern IntPtr SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hwnd, IntPtr processId);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RectNative rect);

    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);

    [DllImport("comctl32.dll")]
    private static extern bool SetWindowSubclass(IntPtr hwnd, SUBCLASSPROC proc, uint id, IntPtr data);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string? className, string? windowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hwnd, System.Text.StringBuilder name, int capacity);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MONITORINFO info);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfoEx(IntPtr monitor, ref MONITORINFOEX info);
}

internal static class DpiLayout
{
    private const int BaseDpi = 96;
    private const int MdtEffectiveDpi = 0;

    /// <summary>
    /// 按<b>屏幕坐标锚点</b>算右下角落位矩形。
    ///
    /// 锚点必须是用户操作的位置（光标、托盘图标），不能用窗口自己的位置：
    /// <c>GetFromWindowId</c> 回答的是"窗口现在在哪块屏"，而不是
    /// "用户点的是哪块屏"。窗口位置一旦漂移（离屏预热、动画、上一次
    /// 落点没更新），它就会忠实地把错误位置继续放大，表现为
    /// "在主屏托盘点击，面板却弹到副屏"。
    ///
    /// 宽度和高度按目标显示器自己的 DPI 换算：多屏缩放不一致时，
    /// 用主屏 DPI 算出来的物理尺寸在副屏上会被裁掉或撑大。
    /// </summary>
    public static Windows.Graphics.RectInt32 ComputeBottomRight(
        Microsoft.UI.Windowing.AppWindow window,
        int anchorX,
        int anchorY,
        int widthDip,
        int heightDip,
        int marginRightDip,
        int marginBottomDip)
    {
        _ = window;

        var display = Microsoft.UI.Windowing.DisplayArea.GetFromPoint(
            new Windows.Graphics.PointInt32(anchorX, anchorY),
            Microsoft.UI.Windowing.DisplayAreaFallback.Nearest);

        if (display is null) return new Windows.Graphics.RectInt32(0, 0, widthDip, heightDip);

        return ComputeBottomRightFor(
            display, widthDip, heightDip, marginRightDip, marginBottomDip);
    }

    private static Windows.Graphics.RectInt32 ComputeBottomRightFor(
        Microsoft.UI.Windowing.DisplayArea display,
        int widthDip,
        int heightDip,
        int marginRightDip,
        int marginBottomDip)
    {
        double scale = GetScale(display);
        var work = display.WorkArea;

        int w = (int)Math.Ceiling(widthDip * scale);
        int h = (int)Math.Ceiling(heightDip * scale);
        int mr = (int)Math.Ceiling(marginRightDip * scale);
        int mb = (int)Math.Ceiling(marginBottomDip * scale);

        w = Math.Min(w, Math.Max(0, work.Width - mr));
        h = Math.Min(h, Math.Max(0, work.Height - mb));

        int x = work.X + work.Width - w - mr;
        int y = work.Y + work.Height - h - mb;
        return new Windows.Graphics.RectInt32(x, y, w, h);
    }

    /// <summary>
    /// 主显示器右下角落位。只用在"还没有锚点"的兜底路径上。
    /// </summary>
    public static Windows.Graphics.RectInt32 ComputeBottomRightOfPrimary(
        Microsoft.UI.Windowing.AppWindow window,
        int widthDip,
        int heightDip,
        int marginRightDip,
        int marginBottomDip)
    {
        _ = window;

        var display = Microsoft.UI.Windowing.DisplayArea.Primary;
        if (display is null) return new Windows.Graphics.RectInt32(0, 0, widthDip, heightDip);

        return ComputeBottomRightFor(
            display, widthDip, heightDip, marginRightDip, marginBottomDip);
    }

    public static Windows.Graphics.RectInt32 ComputeBottomCenter(Microsoft.UI.Windowing.AppWindow window, int anchorX, int anchorY, int widthDip, int heightDip, int marginBottomDip)
    {
        var display = Microsoft.UI.Windowing.DisplayArea.GetFromPoint(
            new Windows.Graphics.PointInt32(anchorX, anchorY),
            Microsoft.UI.Windowing.DisplayAreaFallback.Nearest);

        if (display is null) return new Windows.Graphics.RectInt32(0, 0, widthDip, heightDip);

        double scale = GetScale(display);
        var work = display.WorkArea;

        int w = (int)Math.Ceiling(widthDip * scale);
        int h = (int)Math.Ceiling(heightDip * scale);
        int mb = (int)Math.Ceiling(marginBottomDip * scale);

        w = Math.Min(w, Math.Max(0, work.Width));
        h = Math.Min(h, Math.Max(0, work.Height - mb));

        int x = work.X + (work.Width - w) / 2;
        int y = work.Y + work.Height - h - mb;
        return new Windows.Graphics.RectInt32(x, y, w, h);
    }

    private static double GetScale(Microsoft.UI.Windowing.DisplayArea display)
    {
        IntPtr hMonitor = Microsoft.UI.Win32Interop.GetMonitorFromDisplayId(display.DisplayId);
        if (hMonitor == IntPtr.Zero) return 1.0;
        int hr = GetDpiForMonitor(hMonitor, MdtEffectiveDpi, out uint dpiX, out _);
        return hr >= 0 && dpiX > 0 ? dpiX / (double)BaseDpi : 1.0;
    }

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
}
