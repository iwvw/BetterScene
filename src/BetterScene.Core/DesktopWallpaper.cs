using System.Runtime.InteropServices;

namespace BetterScene.Core;

/// <summary>
/// Windows 桌面壁纸接口（<c>IDesktopWallpaper</c>，Windows 8 起）。
///
/// 为什么不用 <c>SPI_SETDESKWALLPAPER</c>：那个是"全局一张"，没法给不同显示器
/// 分配不同壁纸；这个接口的 <c>SetWallpaper(monitorID, path)</c> 可以按显示器设。
/// 这也正是 Windows 自己多显示器壁纸用的接口。
///
/// 两个已经踩过的坑：
/// - 这个类是 <b>LocalServer</b>（"Desktop Wallpaper Factory"，RunAs Interactive User），
///   必须用 <c>CLSCTX_LOCAL_SERVER</c> 创建；用默认的 in-proc 会拿到 0x80040154（类未注册）。
/// - 它枚举到的显示器 Id 带 <c>#{GUID}</c> 后缀，和我们的 <c>DisplayTarget.Id</c> 差一个后缀，
///   比对前先用 <see cref="SceneWallpapers.BaseId"/> 归一。
///
/// 所有方法都不抛异常：失败返回 false / 空列表，由调用方回退到 SPI 全局设置。
/// </summary>
public static class DesktopWallpaper
{
    private const uint ClsctxLocalServer = 4;
    private const int S_OK = 0;

    private static readonly Guid ClsidDesktopWallpaper = new("C2CF3110-460e-4fc1-b9d0-8a1c0c9cc4bd");
    private static readonly Guid IidDesktopWallpaper = new("b92b56a9-8b55-4e14-9a89-0199bbb6f93b");

    /// <summary>探测成功一次就记下来；失败不缓存，下次还会重试（Shell 可能还没起来）。</summary>
    private static bool _available;
    private static bool _loggedFailure;

    public static bool IsAvailable
    {
        get
        {
            if (_available) return true;

            IDesktopWallpaper? wallpaper = Create();
            if (wallpaper is null) return false;

            Release(wallpaper);
            _available = true;
            return true;
        }
    }

    /// <summary>当前活动显示器的 Id（带 <c>#{GUID}</c> 后缀）。拿不到时返回空列表。</summary>
    public static List<string> MonitorIds()
    {
        var result = new List<string>();

        IDesktopWallpaper? wallpaper = Create();
        if (wallpaper is null) return result;

        try
        {
            if (wallpaper.GetMonitorDevicePathCount(out uint count) != S_OK) return result;

            for (uint i = 0; i < count; i++)
            {
                if (wallpaper.GetMonitorDevicePathAt(i, out IntPtr pointer) != S_OK) continue;

                string? id = TakeString(pointer);
                if (!string.IsNullOrWhiteSpace(id)) result.Add(id);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"enumerate wallpaper monitors failed: {ex.Message}");
        }
        finally
        {
            Release(wallpaper);
        }

        return result;
    }

    /// <summary>读某台显示器当前的壁纸路径；读不到返回 null。</summary>
    public static string? GetWallpaper(string monitorId)
    {
        IDesktopWallpaper? wallpaper = Create();
        if (wallpaper is null) return null;

        try
        {
            if (wallpaper.GetWallpaper(monitorId, out IntPtr pointer) != S_OK) return null;
            return TakeString(pointer);
        }
        catch (Exception ex)
        {
            Log.Warn($"read wallpaper failed: {ex.Message}");
            return null;
        }
        finally
        {
            Release(wallpaper);
        }
    }

    /// <summary>给某台显示器设壁纸。<paramref name="monitorId"/> 为 null 表示所有显示器。</summary>
    public static bool Set(string? monitorId, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;

        IDesktopWallpaper? wallpaper = Create();
        if (wallpaper is null) return false;

        try
        {
            int hr = wallpaper.SetWallpaper(monitorId!, path);
            if (hr != S_OK)
            {
                Log.Warn($"set wallpaper failed (monitor={monitorId ?? "*"}) hr=0x{hr:X8}");
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"set wallpaper threw: {ex.Message}");
            return false;
        }
        finally
        {
            Release(wallpaper);
        }
    }

    private static IDesktopWallpaper? Create()
    {
        try
        {
            Guid clsid = ClsidDesktopWallpaper;
            Guid iid = IidDesktopWallpaper;

            int hr = CoCreateInstance(ref clsid, IntPtr.Zero, ClsctxLocalServer, ref iid, out IntPtr pointer);
            if (hr != S_OK)
            {
                LogFailureOnce($"desktop wallpaper api unavailable: CoCreateInstance hr=0x{hr:X8}");
                return null;
            }

            try
            {
                return (IDesktopWallpaper)Marshal.GetObjectForIUnknown(pointer);
            }
            finally
            {
                Marshal.Release(pointer);
            }
        }
        catch (Exception ex)
        {
            LogFailureOnce($"desktop wallpaper api unavailable: {ex.Message}");
            return null;
        }
    }

    private static void LogFailureOnce(string message)
    {
        if (_loggedFailure) return;
        _loggedFailure = true;
        Log.Warn(message);
    }

    private static string? TakeString(IntPtr pointer)
    {
        if (pointer == IntPtr.Zero) return null;

        try
        {
            return Marshal.PtrToStringUni(pointer);
        }
        finally
        {
            Marshal.FreeCoTaskMem(pointer);
        }
    }

    private static void Release(object instance)
    {
        try
        {
            if (Marshal.IsComObject(instance)) Marshal.ReleaseComObject(instance);
        }
        catch (Exception ex)
        {
            Log.Debug($"release wallpaper com object failed: {ex.Message}");
        }
    }

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(
        ref Guid clsid,
        IntPtr outer,
        uint clsctx,
        ref Guid iid,
        out IntPtr instance);

    [ComImport]
    [Guid("b92b56a9-8b55-4e14-9a89-0199bbb6f93b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDesktopWallpaper
    {
        [PreserveSig] int SetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string monitorId, [MarshalAs(UnmanagedType.LPWStr)] string wallpaper);
        [PreserveSig] int GetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string monitorId, out IntPtr wallpaper);
        [PreserveSig] int GetMonitorDevicePathAt(uint monitorIndex, out IntPtr monitorId);
        [PreserveSig] int GetMonitorDevicePathCount(out uint count);
        [PreserveSig] int GetMonitorRECT([MarshalAs(UnmanagedType.LPWStr)] string monitorId, out MonitorRect rect);
        [PreserveSig] int SetBackgroundColor(uint color);
        [PreserveSig] int GetBackgroundColor(out uint color);
        [PreserveSig] int SetPosition(int position);
        [PreserveSig] int GetPosition(out int position);
        [PreserveSig] int SetSlideshow(IntPtr items);
        [PreserveSig] int GetSlideshow(out IntPtr items);
        [PreserveSig] int SetSlideshowOptions(int options, uint slideshowTick);
        [PreserveSig] int GetSlideshowOptions(out int options, out uint slideshowTick);
        [PreserveSig] int AdvanceSlideshow([MarshalAs(UnmanagedType.LPWStr)] string monitorId, int direction);
        [PreserveSig] int GetStatus(out int state);
        [PreserveSig] int Enable(int enable);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
}