using BetterScene.Core;

namespace BetterScene.App.Services;

/// <summary>
/// 壁纸轮换的调度。
///
/// 和 <see cref="AutoSceneService"/> 同一套思路:走"状态对齐"而不是精确一次性定时器——
/// 每分钟算一次"现在是不是该换下一张了",睡眠 / 休眠 / 程序重启回来都能收敛,
/// 不会因为错过某个时刻就再也不换。
///
/// 只对"当前正在显示的那个场景"轮换:后台那个明暗的集合不动,
/// 免得切过去时发现它自己跳了好几张。
/// </summary>
public sealed class WallpaperRotationService : IDisposable
{
    private readonly object _gate = new();
    private Timer? _timer;
    private bool _disposed;

    /// <summary>到点该换壁纸了。参数是当前生效的场景,在后台线程触发。</summary>
    public event Action<SystemTheme>? RotationRequested;

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed) return;

            // 首次延迟 20 秒,避开启动那一波(显示器枚举、更新检查、首屏渲染)。
            _timer ??= new Timer(_ => Tick(), null, TimeSpan.FromSeconds(20), TimeSpan.FromMinutes(1));
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    private void Tick()
    {
        if (_disposed) return;

        try
        {
            SystemTheme theme = App.SceneTheme ?? ThemeSwitcher.Current;
            SceneWallpapers scene = App.Settings.WallpapersFor(theme);
            DateTime now = DateTime.UtcNow;

            bool changed = false;

            foreach (string monitorId in RotationTargets())
            {
                WallpaperSet set = scene.For(SceneWallpapers.BaseId(monitorId));

                if (!WallpaperRotation.IsDue(set, now)) continue;
                if (!WallpaperRotation.Advance(set, now)) continue;

                Log.Info($"wallpaper rotated for {theme} ({DescribeMonitor(monitorId)})");
                changed = true;
            }

            if (!changed) return;

            SettingsStore.SaveDeferred(App.Settings);
            RotationRequested?.Invoke(theme);
        }
        catch (Exception ex)
        {
            Log.Warn($"wallpaper rotation failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 需要检查轮换的显示器。拿不到壁纸接口时退化成"单个目标"，
    /// 于是只会推进兜底的那一套——和加多显示器支持之前的行为一致。
    /// </summary>
    private static List<string> RotationTargets()
    {
        List<string> monitors = DesktopWallpaper.MonitorIds();
        if (monitors.Count == 0) monitors.Add(string.Empty);
        return monitors;
    }

    private static string DescribeMonitor(string monitorId) =>
        string.IsNullOrEmpty(monitorId) ? "all" : SceneWallpapers.BaseId(monitorId);

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }
}