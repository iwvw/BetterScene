using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace BetterScene.Core;

public enum SystemTheme
{
    Light,
    Dark,
}

/// <summary>
/// 记录「明暗注册表变化是不是我们自己写的」。
///
/// 场景切换与自动场景都依赖 AppsUseLightTheme，但两边都可能写这个键。
/// 没有这个标记时，手动切换场景会被自动场景的轮询当成「系统变了」，
/// 于是刚切过去又被切回来 —— 这就是「切换不精确」的直接来源。
/// </summary>
public static class ThemeChangeOrigin
{
    private const long GraceMs = 3000;
    private static long _selfWriteUntilMs;

    public static void MarkSelfWrite()
    {
        Interlocked.Exchange(ref _selfWriteUntilMs, MonoClock.NowMs + GraceMs);
    }

    /// <summary>
    /// true 表示当前这次注册表变化发生在我们自己写入后的宽限期内。
    /// </summary>
    public static bool IsRecentSelfWrite
    {
        get
        {
            long until = Interlocked.Read(ref _selfWriteUntilMs);
            return until != 0 && MonoClock.NowMs < until;
        }
    }
}

public static class ThemeSwitcher
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    private const string DwmKey = @"Software\Microsoft\Windows\DWM";

    private const uint WM_SETTINGCHANGE = 0x001A;
    private const uint WM_THEMECHANGED = 0x031A;
    private const int HWND_BROADCAST = 0xFFFF;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const uint SPI_SETDESKWALLPAPER = 0x0014;
    private const uint SPIF_UPDATEINIFILE = 0x01;
    private const uint SPIF_SENDWININICHANGE = 0x02;
    private const uint BroadcastTimeoutMs = 5000;

    private sealed record Request(SystemTheme Theme, SceneWallpapers Wallpapers, string? ThemeFile, bool ApplyThemeWallpaper);

    private static readonly object QueueGate = new();
    private static Request? _pending;
    private static long _dueMs;
    private static Thread? _worker;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeoutW(IntPtr hwnd, uint message, IntPtr wParam, string? lParam, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint action, uint param, string? value, uint winIni);

    public static SystemTheme Current
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
                return key?.GetValue("AppsUseLightTheme") is int value && value == 0
                    ? SystemTheme.Dark
                    : SystemTheme.Light;
            }
            catch
            {
                return SystemTheme.Light;
            }
        }
    }

    /// <summary>
    /// 系统明暗被我们改写并广播完成之后触发，参数是新的主题。
    ///
    /// 贴在任务栏上的东西（托盘图标）订阅这里就够了：
    /// 是程序自己写的注册表，所以这一刻的结果是确定的，
    /// 不需要再去轮询注册表或采样任务栏像素——那两条路都有延迟，
    /// 只会让图标在正确值之间来回跳。
    ///
    /// 注意：在主题应用线程上触发，订阅方自己负责切回 UI 线程。
    /// </summary>
    public static event Action<SystemTheme>? Applied;

    private static void NotifyApplied(SystemTheme theme)
    {
        try
        {
            Applied?.Invoke(theme);
        }
        catch (Exception ex)
        {
            Log.Warn($"theme applied handler failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 任务栏当前是不是深色（<c>SystemUsesLightTheme</c> = 0）。
    ///
    /// 只用于启动时取一次初值。运行期的明暗变化由我们自己推送，
    /// 不再靠反复读这个键去猜——写和渲染之间有延迟，猜出来的值会来回跳。
    /// </summary>
    public static bool IsTaskbarDark
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
                return key?.GetValue("SystemUsesLightTheme") is int value && value == 0;
            }
            catch
            {
                return false;
            }
        }
    }

    public static bool IsSupported
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey, writable: true);
                return key is not null;
            }
            catch
            {
                return false;
            }
        }
    }

    public static void EnsurePersonalize(SystemTheme theme)
    {
        try
        {
            ThemeChangeOrigin.MarkSelfWrite();

            int flag = theme == SystemTheme.Dark ? 0 : 1;
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(PersonalizeKey, writable: true);

            if (key.GetValue("AppsUseLightTheme") is not int apps || apps != flag)
            {
                key.SetValue("AppsUseLightTheme", flag, RegistryValueKind.DWord);
            }

            if (key.GetValue("SystemUsesLightTheme") is not int system || system != flag)
            {
                key.SetValue("SystemUsesLightTheme", flag, RegistryValueKind.DWord);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"ensure personalize failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 强制外壳重绘任务栏。
    ///
    /// Windows 11 上副屏任务栏经常不跟随明暗（详见 <see cref="ImmersiveColorPolicy"/>），
    /// 社区验证有效的绕法是"把『在开始和任务栏上显示强调色』来回拨一次"。
    ///
    /// 这里连写两次（反值 → 原值）、中间不广播：explorer 稍后处理通知时才读注册表，
    /// 读到的仍是原值，所以正常情况下看不到闪烁，但重绘被触发了。
    /// 键不存在时（用户从没动过这个选项）直接跳过，不凭空创建。
    /// </summary>
    private static void NudgeTaskbarRepaint()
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

    public static void Enqueue(SystemTheme theme, SceneWallpapers wallpapers, int delayMs = 0)
    {
        EnqueueCore(new Request(theme, wallpapers, null, ApplyThemeWallpaper: false), delayMs);
    }

    /// <summary>
    /// 应用主题文件。
    ///
    /// <paramref name="wallpapers"/> 是场景的壁纸配置（含按显示器覆盖）：只要有配置，
    /// 就会在主题文件应用完成之后压上去，主题文件只负责强调色与明暗。
    ///
    /// <paramref name="applyThemeWallpaper"/> 只在没有任何自定义壁纸时才有意义——
    /// 决定是否沿用主题文件里打包的那张壁纸。跟随系统模式传 false，表示不碰壁纸。
    /// </summary>
    public static void EnqueueTheme(SystemTheme theme, string themeFile, SceneWallpapers wallpapers, bool applyThemeWallpaper, int delayMs = 0)
    {
        EnqueueCore(new Request(theme, wallpapers, themeFile, applyThemeWallpaper), delayMs);
    }

    private static void EnqueueCore(Request request, int delayMs)
    {
        long due = MonoClock.NowMs + Math.Max(0, delayMs);

        lock (QueueGate)
        {
            _pending = request;

            if (due > _dueMs) _dueMs = due;
            if (_worker is null) StartWorkerLocked();

            Monitor.Pulse(QueueGate);
        }
    }

    private static void StartWorkerLocked()
    {
        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "BetterScene.ThemeApply",
        };

        // 主题切换要走 IThemeManager2 等 COM 组件，按 STA 起线程更稳妥。
        // 之前没设，能跑但属于"不确定是否安全"的状态。
        try
        {
            _worker.SetApartmentState(ApartmentState.STA);
        }
        catch (PlatformNotSupportedException)
        {
            Log.Warn("ThemeApply thread: SetApartmentState(STA) not supported");
        }

        _worker.Start();
    }

    private static void WorkerLoop()
    {
        while (true)
        {
            try
            {
            Request? request;
            long due;

            lock (QueueGate)
            {
                while (_pending is null) Monitor.Wait(QueueGate, 400);

                request = _pending;
                due = _dueMs;
                _pending = null;
            }

            long remainingMs = due - MonoClock.NowMs;
            if (remainingMs > 0)
            {
                bool superseded = false;
                lock (QueueGate)
                {
                    while (_pending is null && MonoClock.NowMs < due)
                    {
                        long wait = due - MonoClock.NowMs;
                        Monitor.Wait(QueueGate, (int)Math.Min(int.MaxValue, wait));
                    }

                    superseded = _pending is not null;
                }

                // 等待期间若来了新请求，丢弃手上这个旧的（新请求会覆盖它）。
                // 原来这里还写了一句 _pending ??= request，但那行永远不执行：
                // 外层已经判断 _pending is not null，??= 是空操作，只会误导读者。
                if (superseded) continue;
            }

            ApplyCore(request);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "theme apply loop failed");
            }
        }
    }

    private static void ApplyCore(Request request)
    {
        ThemeChangeOrigin.MarkSelfWrite();

        int flag = request.Theme == SystemTheme.Dark ? 0 : 1;

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(PersonalizeKey, writable: true);
            key.SetValue("AppsUseLightTheme", flag, RegistryValueKind.DWord);
            key.SetValue("SystemUsesLightTheme", flag, RegistryValueKind.DWord);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "write personalize keys failed");
        }

        NudgeTaskbarRepaint();
        ImmersiveColorPolicy.Refresh();

        bool ok = Broadcast();
        Log.Info($"system theme set to {request.Theme} (broadcast={(ok ? "ok" : "failed")})");

        if (!ok)
        {
            Thread.Sleep(250);
            ok = Broadcast();
            Log.Info($"system theme broadcast retried ({(ok ? "ok" : "failed")})");
        }

        // 广播已发完，任务栏明暗此刻就是 request.Theme。
        // 立刻通知订阅方（托盘图标），不要等到主题文件应用完——
        // 那一步要写壁纸和强调色，可能耗时数秒，图标会明显滞后。
        // 后面 ThemeFileService 里的 EnsurePersonalize 用的也是 request.Theme，
        // 不会把结果改成别的值。
        NotifyApplied(request.Theme);

        if (!string.IsNullOrWhiteSpace(request.ThemeFile))
        {
            ThemeApplyResult result = ThemeFileService.Apply(request.ThemeFile!, request.Theme, request.ApplyThemeWallpaper);
            if (!result.Success)
            {
                Log.Warn($"apply theme file failed: {result.Error}");
            }
            else
            {
                EnsurePersonalize(request.Theme);
            }
        }

        ApplySceneWallpapers(request.Wallpapers);

        ScheduleRepair();
    }

    private static void ScheduleRepair()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1200).ConfigureAwait(false);
                ThemeRepair.ReapplyCurrentTheme();

                // 修补完成 = 这一轮主题切换真正结束（重绘、画刷重建、字形缓存
                // 全部落定）。工作集回收要等这一刻之后才有意义。
            }
            catch (Exception ex)
            {
                Log.Warn($"theme repair failed: {ex.Message}");
            }
            finally
            {
                NotifySettled();
            }
        });
    }

    /// <summary>
    /// 一轮主题切换彻底结束时触发（注册表已写、<see cref="Applied"/> 已广播、
    /// 延迟修补 <see cref="ThemeRepair.ReapplyCurrentTheme"/> 也跑完了）。
    ///
    /// 与 <see cref="Applied"/> 的区别：Applied 只代表「注册表写完」，
    /// 此时界面刚收到通知、还没重绘完；而且之后 1200ms 还会再修补一次。
    /// 想在最重的渲染都结束之后再做事（比如回收工作集），订阅这里。
    ///
    /// 注意：在后台线程上触发，订阅方自己负责切回 UI 线程。
    /// </summary>
    public static event Action? Settled;

    private static void NotifySettled()
    {
        try
        {
            Settled?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Warn($"theme settled handler failed: {ex.Message}");
        }
    }

    public static bool Apply(SystemTheme theme) => Apply(theme, nudge: false);

    public static bool Apply(SystemTheme theme, bool nudge)
    {
        try
        {
            // 先声明「这次变化是我自己写的」，避免自动场景逻辑把它当成系统切换。
            ThemeChangeOrigin.MarkSelfWrite();

            int flag = theme == SystemTheme.Dark ? 0 : 1;
            using (var key = Registry.CurrentUser.CreateSubKey(PersonalizeKey, writable: true))
            {
                key.SetValue("AppsUseLightTheme", flag, RegistryValueKind.DWord);
                key.SetValue("SystemUsesLightTheme", flag, RegistryValueKind.DWord);
            }

            bool ok = Broadcast();
            if (!ok)
            {
                // 与 ApplyCore 保持一致:广播失败重试一次。
                Thread.Sleep(250);
                ok = Broadcast();
            }
            Log.Info($"system theme set to {theme} (broadcast={(ok ? "ok" : "failed")})");

            NotifyApplied(theme);
            return ok;
        }
        catch (Exception ex)
        {
            Log.Error(ex, $"set system theme failed ({theme})");
            return false;
        }
    }

    /// <summary>
    /// 把场景壁纸落到桌面。
    ///
    /// 能按显示器分别设就分开设（外接屏和内屏可以不同）；接口不可用或没有可用图时，
    /// 退回"全局一张"的 <c>SPI_SETDESKWALLPAPER</c>，行为与本改动之前一致。
    /// </summary>
    public static void ApplySceneWallpapers(SceneWallpapers wallpapers)
    {
        if (wallpapers is null || !wallpapers.HasAny()) return;

        if (WallpaperApplier.ApplyPerMonitor(wallpapers) > 0) return;

        string? fallback = WallpaperRotation.Current(wallpapers.All);
        if (string.IsNullOrWhiteSpace(fallback))
        {
            Log.Warn("apply wallpapers: no usable image");
            return;
        }

        ApplyWallpaper(fallback);
    }

    public static bool ApplyWallpaper(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;

        try
        {
            string full = Environment.ExpandEnvironmentVariables(path);
            if (!File.Exists(full))
            {
                Log.Warn($"wallpaper missing: {full}");
                return false;
            }

            bool ok = SystemParametersInfoW(SPI_SETDESKWALLPAPER, 0, full,
                SPIF_UPDATEINIFILE | SPIF_SENDWININICHANGE);

            if (!ok) Log.Warn("SystemParametersInfo(SPI_SETDESKWALLPAPER) failed");
            return ok;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "set wallpaper failed");
            return false;
        }
    }

    public static string? CurrentWallpaper()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
            return key?.GetValue("WallPaper") as string;
        }
        catch
        {
            return null;
        }
    }

    public static bool Broadcast()
    {
        bool settingOk = SendAll(WM_SETTINGCHANGE, "ImmersiveColorSet");
        bool themeOk = SendAll(WM_THEMECHANGED, null);

        return settingOk && themeOk;
    }

    private static bool SendAll(uint message, string? payload)
    {
        try
        {
            IntPtr result = SendMessageTimeoutW(new IntPtr(HWND_BROADCAST), message, IntPtr.Zero, payload,
                SMTO_ABORTIFHUNG, BroadcastTimeoutMs, out IntPtr outResult);

            if (result == IntPtr.Zero)
            {
                int code = Marshal.GetLastWin32Error();
                Log.Warn($"broadcast msg=0x{message:X} failed code={code}");
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"broadcast msg=0x{message:X} threw: {ex.Message}");
            return false;
        }
    }
}
