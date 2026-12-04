namespace BetterScene.Core;

/// <summary>
/// 把某个场景的壁纸配置落到桌面。
/// </summary>
public static class WallpaperApplier
{
    /// <summary>
    /// 按显示器分别应用。返回实际设置成功的屏数。
    ///
    /// 返回 0 表示这条路没走通（接口不可用、或没有可用的图），
    /// 调用方应当回退到"全局一张"的 <c>SPI_SETDESKWALLPAPER</c>。
    /// </summary>
    public static int ApplyPerMonitor(SceneWallpapers scene)
    {
        if (!scene.HasAny()) return 0;

        List<string> monitors = DesktopWallpaper.MonitorIds();
        if (monitors.Count == 0) return 0;

        int applied = 0;

        foreach (string monitorId in monitors)
        {
            WallpaperSet set = scene.For(SceneWallpapers.BaseId(monitorId));
            string? path = WallpaperRotation.Current(set);
            if (string.IsNullOrWhiteSpace(path)) continue;

            if (DesktopWallpaper.Set(monitorId, path)) applied++;
        }

        return applied;
    }

    /// <summary>这台显示器当前会显示哪一张（诊断/展示用）。</summary>
    public static string? CurrentFor(SceneWallpapers scene, string? monitorId) =>
        WallpaperRotation.Current(scene.For(SceneWallpapers.BaseId(monitorId)));
}