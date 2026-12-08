using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace BetterScene.Core;

/// <summary>
/// 让 explorer 重新读取任务栏设置、并在需要时重建副屏任务栏。
///
/// 为什么要这么费劲：Windows 11 里主屏任务栏（<c>Shell_TrayWnd</c>）和副屏任务栏
/// （<c>Shell_SecondaryTrayWnd</c>）是两种不同的窗口。切明暗时只改注册表 +
/// 广播 <c>ImmersiveColorSet</c>，副屏任务栏经常不跟着换（有时要过很久才补上，
/// 有时一直停在旧主题）。社区（Auto Dark Mode、TranslucentTB、多个主题切换脚本）
/// 的共同结论是：Windows 没有公开 API 能让副屏任务栏重新读主题，
/// 能可靠做到的只有两种——重启 explorer，或者让 explorer 把副屏任务栏重建一次。
///
/// 本类做两件事：
/// 1. <see cref="Ping"/>：给主/副任务栏窗口逐个 + 全局广播一轮"重新读设置"消息
///    （含 <c>TraySettings</c>，社区验证这是唯一能让任务栏重读设置的消息）；
/// 2. <see cref="RebuildSecondaryTaskbars"/>：临时把「在所有显示器上显示任务栏」
///    关掉再打开，让 explorer 销毁并重建副屏任务栏——新建的任务栏必然读到当前主题。
/// </summary>
public static class TaskbarRefresh
{
    private const uint WM_SETTINGCHANGE = 0x001A;
    private const uint WM_THEMECHANGED = 0x031A;
    private const uint WM_DWMCOLORIZATIONCOLORCHANGED = 0x0320;
    private const int HWND_BROADCAST = 0xFFFF;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const uint SendTimeoutMs = 2000;

    private const string ClassPrimary = "Shell_TrayWnd";
    private const string ClassSecondary = "Shell_SecondaryTrayWnd";

    private const string AdvancedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    private const string ShowOnAllDisplays = "MMTaskbarEnabled";

    /// <summary>有多个任务栏时才发这些消息，省得单屏机器白跑。</summary>
    private static readonly string[] Areas =
    {
        "ImmersiveColorSet",
        "TraySettings",
        "UserColorPrevalence",
    };

    /// <summary>切换主题后是否重建副屏任务栏。由 App 层按设置写入。</summary>
    public static bool RebuildSecondaryEnabled { get; set; } = true;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeoutW(IntPtr hwnd, uint message, IntPtr wParam, string? lParam, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumWindows(EnumProc callback, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClassNameW(IntPtr hwnd, StringBuilder name, int max);

    private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);

    /// <summary>
    /// 给每个任务栏窗口（主屏 + 副屏）以及全局广播一轮"设置变了，重新读一遍"。
    ///
    /// 直接发给窗口很重要：广播会被忙的窗口丢掉，而这类"重画任务栏"的消息丢一次
    /// 就没有第二次机会（用户看到的就是"没跟上"）。
    /// </summary>
    public static void Ping()
    {
        try
        {
            foreach (IntPtr tray in TrayWindows())
            {
                foreach (string area in Areas) Send(tray, WM_SETTINGCHANGE, area);
                Send(tray, WM_THEMECHANGED, null);
                Send(tray, WM_DWMCOLORIZATIONCOLORCHANGED, null);
            }

            foreach (string area in Areas) Send(new IntPtr(HWND_BROADCAST), WM_SETTINGCHANGE, area);
            Send(new IntPtr(HWND_BROADCAST), WM_THEMECHANGED, null);
            Send(new IntPtr(HWND_BROADCAST), WM_DWMCOLORIZATIONCOLORCHANGED, null);
        }
        catch (Exception ex)
        {
            Log.Debug($"taskbar ping failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 重建副屏任务栏。返回 true 表示任务栏确实消失过并又回来了。
    ///
    /// 实现：<c>HKCU\...\Explorer\Advanced\MMTaskbarEnabled = 0</c> + 广播 <c>TraySettings</c>
    /// → explorer 销毁副屏任务栏；恢复原值（原本不存在就删除）+ 再广播 → 重新创建。
    ///
    /// 代价是副屏任务栏会消失约 0.5–1 秒；这是目前唯一能保证它跟上主题的办法。
    /// 任何异常都会把注册表值恢复原样。
    /// </summary>
    public static bool RebuildSecondaryTaskbars()
    {
        if (!HasSecondaryTaskbar()) return false;

        object? original = ReadShowOnAllDisplays();
        bool existed = original is not null;

        try
        {
            Log.Info("rebuilding secondary taskbar to pick up the theme");

            WriteShowOnAllDisplays(0);
            BroadcastTraySettings();

            bool gone = WaitForSecondary(present: false, timeoutMs: 2500);
            if (!gone) Log.Warn("secondary taskbar did not disappear");

            RestoreShowOnAllDisplays();
            BroadcastTraySettings();

            bool back = WaitForSecondary(present: true, timeoutMs: 4000);
            for (int attempt = 0; attempt < 4 && !back; attempt++)
            {
                Thread.Sleep(350);
                BroadcastTraySettings();
                back = WaitForSecondary(present: true, timeoutMs: 1500);
            }

            Log.Info($"secondary taskbar rebuilt (gone={gone} back={back})");
            return back;
        }
        catch (Exception ex)
        {
            Log.Warn($"rebuild secondary taskbar failed: {ex.Message}");
            return false;
        }
        finally
        {
            RestoreShowOnAllDisplays();
        }

        void RestoreShowOnAllDisplays()
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(AdvancedKey, writable: true);
                if (key is null) return;

                if (existed) key.SetValue(ShowOnAllDisplays, original!, RegistryValueKind.DWord);
                else key.DeleteValue(ShowOnAllDisplays, throwOnMissingValue: false);
            }
            catch (Exception ex)
            {
                Log.Warn($"restore {ShowOnAllDisplays} failed: {ex.Message}");
            }
        }
    }

    private static void BroadcastTraySettings() =>
        Send(new IntPtr(HWND_BROADCAST), WM_SETTINGCHANGE, "TraySettings");

    private static bool WaitForSecondary(bool present, int timeoutMs)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            if (HasSecondaryTaskbar() == present) return true;
            if (watch.ElapsedMilliseconds >= timeoutMs) return false;
            Thread.Sleep(25);
        }
    }

    private static bool HasSecondaryTaskbar()
    {
        bool found = false;
        EnumWindows((hwnd, _) =>
        {
            if (ClassName(hwnd) == ClassSecondary)
            {
                found = true;
                return false;
            }
            return true;
        }, IntPtr.Zero);

        return found;
    }

    private static List<IntPtr> TrayWindows()
    {
        var list = new List<IntPtr>();
        EnumWindows((hwnd, _) =>
        {
            string cls = ClassName(hwnd);
            if (cls == ClassPrimary || cls == ClassSecondary) list.Add(hwnd);
            return true;
        }, IntPtr.Zero);

        return list;
    }

    private static string ClassName(IntPtr hwnd)
    {
        var buffer = new StringBuilder(64);
        int len = GetClassNameW(hwnd, buffer, buffer.Capacity);
        return len > 0 ? buffer.ToString(0, len) : string.Empty;
    }

    private static void Send(IntPtr hwnd, uint message, string? payload)
    {
        try
        {
            SendMessageTimeoutW(hwnd, message, IntPtr.Zero, payload, SMTO_ABORTIFHUNG, SendTimeoutMs, out _);
        }
        catch (Exception ex)
        {
            Log.Debug($"send 0x{message:X} failed: {ex.Message}");
        }
    }

    private static object? ReadShowOnAllDisplays()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(AdvancedKey);
            return key?.GetValue(ShowOnAllDisplays);
        }
        catch (Exception ex)
        {
            Log.Debug($"read {ShowOnAllDisplays} failed: {ex.Message}");
            return null;
        }
    }

    private static void WriteShowOnAllDisplays(int value)
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(AdvancedKey, writable: true);
        key.SetValue(ShowOnAllDisplays, value, RegistryValueKind.DWord);
    }
}
