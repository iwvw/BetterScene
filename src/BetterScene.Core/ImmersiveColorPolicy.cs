using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace BetterScene.Core;

/// <summary>
/// 让外壳（explorer / DWM）重新评估一遍"沉浸式颜色策略"。
///
/// 为什么需要它：只写注册表 + 广播 <c>WM_SETTINGCHANGE</c> 时，Windows 11 的
/// <b>副屏任务栏</b>经常不跟着换（切到浅色尤其明显，睡眠中切主题几乎必现）。
/// 这是 Windows 自身的重绘问题，主题切换类工具普遍要靠额外的强制刷新绕开。
///
/// 做法：调用 <c>uxtheme.dll</c> 的未公开导出 <b>序号 104</b>
/// （社区通称 <c>RefreshImmersiveColorPolicyState</c>，无参数、返回 void）。
/// 它不在任何头文件里，只能按序号取，所以全程容错：取不到就是空操作，
/// 绝不影响主题切换本身。
/// </summary>
public static class ImmersiveColorPolicy
{
    private const int RefreshOrdinal = 104;

    private const string DwmKey = @"Software\Microsoft\Windows\DWM";

    private static readonly object Gate = new();
    private static RefreshDelegate? _refresh;
    private static bool _probed;

    /// <summary>重新评估颜色策略。系统里没有该导出时是空操作。</summary>
    public static void Refresh()
    {
        try
        {
            Resolve()?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Debug($"immersive color refresh failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 强制任务栏重绘。
    ///
    /// Windows 11 上副屏任务栏经常不跟随明暗（见本类说明），社区验证有效的绕法是
    /// "把『在开始和任务栏上显示强调色』来回拨一次"。这里连写两次（反值 → 原值）、
    /// 中间不广播：explorer 稍后处理通知时才读注册表，读到的仍是原值，
    /// 所以正常情况下看不到闪烁，但重绘被触发了。
    ///
    /// 键不存在时（用户从没动过这个选项）直接跳过，不凭空创建。
    /// </summary>
    public static void ForceTaskbarRepaint()
    {
        try
        {
            using RegistryKey? dwm = Registry.CurrentUser.OpenSubKey(DwmKey, writable: true);
            if (dwm?.GetValue("ColorPrevalence") is not int current) return;

            dwm.SetValue("ColorPrevalence", current == 0 ? 1 : 0, RegistryValueKind.DWord);
            dwm.SetValue("ColorPrevalence", current, RegistryValueKind.DWord);
        }
        catch (Exception ex)
        {
            Log.Debug($"taskbar repaint nudge failed: {ex.Message}");
        }
    }

    private static RefreshDelegate? Resolve()
    {
        lock (Gate)
        {
            if (_probed) return _refresh;
            _probed = true;

            try
            {
                IntPtr module = LoadLibraryW("uxtheme.dll");
                if (module == IntPtr.Zero) return null;

                IntPtr proc = GetProcAddress(module, new IntPtr(RefreshOrdinal));
                if (proc == IntPtr.Zero)
                {
                    Log.Debug("uxtheme ordinal 104 not found; immersive color refresh disabled");
                    return null;
                }

                _refresh = Marshal.GetDelegateForFunctionPointer<RefreshDelegate>(proc);
                Log.Info($"immersive color refresh available (uxtheme ordinal {RefreshOrdinal})");
                return _refresh;
            }
            catch (Exception ex)
            {
                Log.Debug($"resolve uxtheme refresh failed: {ex.Message}");
                return null;
            }
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void RefreshDelegate();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, IntPtr ordinal);
}