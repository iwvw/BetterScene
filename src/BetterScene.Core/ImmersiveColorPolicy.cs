using System.Runtime.InteropServices;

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