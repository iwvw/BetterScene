using System.Text.Json;
using System.Text.Json.Serialization;

namespace BetterScene.Core;

public sealed class AppSettings
{
    public string Theme { get; set; } = "default";
    public string BackdropStyle { get; set; } = "Acrylic";
    public bool StartWithWindows { get; set; }
    public bool StartMinimized { get; set; }

    /// <summary>
    /// 切换明暗主题后重建副屏任务栏。
    ///
    /// 副屏任务栏（Shell_SecondaryTrayWnd）经常不跟着换主题，且没有公开 API 能让它
    /// 重读主题；让 explorer 重建一次是唯一可靠的办法。代价是副屏任务栏会消失约 1 秒。
    /// </summary>
    public bool FixSecondaryTaskbar { get; set; } = true;
    public string CloseBehavior { get; set; } = "tray";
    public bool ShowTrayIcon { get; set; } = true;
    public string HotkeyToggleScene { get; set; } = "Ctrl+Alt+D";
    public string HotkeyTogglePanel { get; set; } = "Ctrl+Alt+B";
    public string HotkeyBrightnessUp { get; set; } = "Ctrl+Alt+=";
    public string HotkeyBrightnessDown { get; set; } = "Ctrl+Alt+-";
    public bool HotkeysEnabled { get; set; } = true;

    public string WheelBrightnessMode { get; set; } = "taskbar";
    public string WheelBrightnessModifier { get; set; } = "None";
    public int BrightnessStep { get; set; } = 5;
    public int HotkeyBrightnessStep { get; set; } = 5;
    public bool ShowBrightnessOsd { get; set; } = true;
    public int BrightnessOsdDurationMs { get; set; } = 1500;

    /// <summary>迷你面板无操作后自动收起的毫秒数。0 = 不自动收起。</summary>
    public int MiniPanelAutoHideMs { get; set; } = 6000;

    /// <summary>亮度 OSD 是否在进度条右侧显示百分比。</summary>
    public bool OsdShowPercent { get; set; } = true;

    /// <summary>GitHub 下载加速前缀。留空则用内置镜像链。</summary>
    public string GitHubAccelerator { get; set; } = string.Empty;

    /// <summary>启动时自动检查更新。</summary>
    public bool AutoCheckUpdate { get; set; } = true;

    /// <summary>是否在程序启动时立即检查一次更新。</summary>
    public bool UpdateCheckOnStartup { get; set; } = true;

    /// <summary>发现新版本后自动下载并安装，无需用户点击。</summary>
    public bool UpdateAutoInstall { get; set; }

    /// <summary>不弹出任何更新通知（仍然可以手动检查）。</summary>
    public bool UpdateSuppressNotifications { get; set; }

    /// <summary>后台检查更新的间隔小时数。0 = 只在启动时检查。</summary>
    public int UpdateCheckIntervalHours { get; set; } = 168;

    /// <summary>上次检查更新的时间（UTC），用于判断是否到了下一个检查周期。</summary>
    public string UpdateLastCheckedUtc { get; set; } = string.Empty;

    /// <summary>已经提醒过的版本号，避免同一版本反复打扰。</summary>
    public string UpdateSkippedVersion { get; set; } = string.Empty;

    public bool LinkDisplays { get; set; }
    public bool AutoScene { get; set; }

    /// <summary>
    /// 显示器卡片在 mini 面板中的稳定顺序（存 DisplayId）。
    /// 无论多场景切换、显卡热插拔或重连，保持既定顺序不乱跳。
    /// </summary>
    public List<string> DisplayOrder { get; set; } = new();

    /// <summary>
    /// 每台显示器在 mini 面板里要显示哪些控制项。
    ///
    /// 键是显示器 Id，值是控制项名称集合（VCP 名称，以及 HDR / 分辨率 /
    /// 刷新率 / 缩放 这几个非 VCP 项）。
    ///
    /// 为什么按显示器分开：不同屏幕的能力和用途差别很大——
    /// 外接屏可能只想调亮度和输入源，内屏可能只想看分辨率和缩放。
    /// 全局一套勾选没法表达这种差异。
    /// </summary>
    public Dictionary<string, List<string>> MiniControlsByDisplay { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 旧版的全局勾选。仅用于迁移到 <see cref="MiniControlsByDisplay"/>，
    /// 迁移完成后不再读写。
    /// </summary>
    public List<string> MiniPanelControls { get; set; } = new();

    public AutoSwitchSettings AutoSwitch { get; set; } = new();

    /// <summary>
    /// 旧版的单张壁纸。仅用于迁移到 <see cref="LightWallpapers"/> / <see cref="DarkWallpapers"/>，
    /// 迁移完立即清空，之后不再读写。
    /// </summary>
    public string LightWallpaper { get; set; } = string.Empty;
    public string DarkWallpaper { get; set; } = string.Empty;

    /// <summary>浅色 / 深色场景各自的壁纸配置（含按显示器覆盖与轮换）。</summary>
    public SceneWallpapers LightWallpapers { get; set; } = new();
    public SceneWallpapers DarkWallpapers { get; set; } = new();

    public string LightThemeFile { get; set; } = string.Empty;
    public string DarkThemeFile { get; set; } = string.Empty;
    public bool UseThemeFiles { get; set; }

    public int UpdateIntervalMs { get; set; } = 500;
    public int CheckVcpWaitMs { get; set; } = 20;
    public bool DisableHighLevel { get; set; }

    public Dictionary<string, int> BrightnessVcpOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> Brightness { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, BrightnessRange> BrightnessRanges { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>取某个明暗场景的壁纸配置。</summary>
    public SceneWallpapers WallpapersFor(SystemTheme theme) =>
        theme == SystemTheme.Dark ? DarkWallpapers : LightWallpapers;
}

/// <summary>
/// 亮度的允许范围（0–100 的百分比）。
///
/// 用 <c>readonly record struct</c> 而不是 class：
/// <see cref="BrightnessHub.RangeOf"/> 会在没配置范围时返回一个共享的"全范围"值，
/// 如果那是引用类型，调用方一改就会污染所有显示器的默认范围。
/// 值类型赋值是拷贝，天然免疫。
/// </summary>
public readonly record struct BrightnessRange(int Lowest, int Highest)
{
    public BrightnessRange() : this(0, 100)
    {
    }

    public bool IsFull => Lowest <= 0 && Highest >= 100;

    public int Clamp(int value)
    {
        int low = Math.Clamp(Lowest, 0, 100);
        int high = Math.Clamp(Highest, low, 100);
        return Math.Clamp(value, low, high);
    }

    public int ToSlider(int value)
    {
        int low = Math.Clamp(Lowest, 0, 100);
        int high = Math.Clamp(Highest, low, 100);
        if (high <= low) return 0;

        int clamped = Math.Clamp(value, low, high);
        return (int)Math.Round((clamped - low) * 100.0 / (high - low));
    }

    public int FromSlider(int slider)
    {
        int low = Math.Clamp(Lowest, 0, 100);
        int high = Math.Clamp(Highest, low, 100);
        if (high <= low) return low;

        int clamped = Math.Clamp(slider, 0, 100);
        return low + (int)Math.Round((high - low) * clamped / 100.0);
    }
}

public static class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new SceneWallpapersConverter() },
    };

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(AppPaths.SettingsFile)) return new AppSettings();
            string json = File.ReadAllText(AppPaths.SettingsFile);
            AppSettings parsed = JsonSerializer.Deserialize<AppSettings>(json, Options) ?? new AppSettings();
            return Normalize(parsed);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "load settings failed, falling back to defaults");

            // 只有「解析失败」才视为文件损坏并备份;IO/权限类失败不移动文件(可能是临时占用)。
            if (ex is JsonException or NotSupportedException)
            {
                BackupCorrupt();
            }

            return new AppSettings();
        }
    }

    private static AppSettings Normalize(AppSettings settings)
    {
        settings.DisplayOrder ??= new List<string>();
        settings.MiniControlsByDisplay ??= new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        settings.MiniPanelControls ??= new List<string>();
        settings.BrightnessVcpOverrides ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        settings.Brightness ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        settings.BrightnessRanges ??= new Dictionary<string, BrightnessRange>(StringComparer.OrdinalIgnoreCase);

        settings.AutoSwitch ??= new AutoSwitchSettings();
        settings.AutoSwitch.Rules ??= new List<SceneRule>();
        settings.AutoSwitch.Conditions ??= new AutoSwitchConditions();
        settings.AutoSwitch.Conditions.BlockingProcesses ??= new List<string>();

        MigrateWallpapers(settings);

        return settings;
    }

    /// <summary>
    /// 补齐壁纸配置结构，并把 0.2.20 及更早的"单张壁纸"字段迁进 <c>All</c>。
    ///
    /// 必须清空旧字段：否则用户把壁纸全删了，重启这里又会把旧值迁回来，
    /// 表现为"删不掉的那张壁纸"。
    ///
    /// 幂等：迁过的配置再跑一遍不会有任何变化。
    /// </summary>
    public static void MigrateWallpapers(AppSettings settings)
    {
        settings.LightWallpapers ??= new SceneWallpapers();
        settings.DarkWallpapers ??= new SceneWallpapers();

        NormalizeScene(settings.LightWallpapers);
        NormalizeScene(settings.DarkWallpapers);

        Adopt(set: settings.LightWallpapers.All, legacy: settings.LightWallpaper);
        Adopt(set: settings.DarkWallpapers.All, legacy: settings.DarkWallpaper);

        settings.LightWallpaper = string.Empty;
        settings.DarkWallpaper = string.Empty;

        static void NormalizeScene(SceneWallpapers scene)
        {
            scene.All ??= new WallpaperSet();
            scene.All.Items ??= new List<string>();
            scene.ByDisplay ??= new Dictionary<string, WallpaperSet>(StringComparer.OrdinalIgnoreCase);

            foreach (WallpaperSet set in scene.ByDisplay.Values)
            {
                set.Items ??= new List<string>();
            }
        }

        static void Adopt(WallpaperSet set, string legacy)
        {
            if (set.Items.Count > 0) return;
            if (string.IsNullOrWhiteSpace(legacy)) return;

            set.Items.Add(legacy);
        }
    }

    private static void BackupCorrupt()
    {
        try
        {
            if (!File.Exists(AppPaths.SettingsFile)) return;
            string backup = AppPaths.SettingsFile + ".corrupt-" + DateTime.Now.ToString("yyyyMMddHHmmss") + "-" + Environment.ProcessId;
            File.Move(AppPaths.SettingsFile, backup, overwrite: true);
            Log.Warn($"corrupt settings backed up to {backup}");
        }
        catch (Exception ex)
        {
            Log.Warn($"backup corrupt settings failed: {ex.Message}");
        }
    }

    public static void Save(AppSettings settings)
    {
        string json;
        try
        {
            json = JsonSerializer.Serialize(settings, Options);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "serialize settings failed");
            return;
        }

        WriteJson(json);
    }

    private static void WriteJson(string json)
    {
        lock (Gate)
        {
            try
            {
                string temp = AppPaths.SettingsFile + "." + Environment.ProcessId + ".tmp";
                File.WriteAllText(temp, json);
                File.Move(temp, AppPaths.SettingsFile, overwrite: true);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "save settings failed");
            }
        }
    }

    public static void SaveDeferred(AppSettings settings)
    {
        string json;
        try
        {
            json = JsonSerializer.Serialize(settings, Options);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "serialize settings (deferred) failed");
            return;
        }

        lock (Gate)
        {
            Pending = json;

            // 已经是"延迟保存"状态就不要反复重置定时器：
            // 高频拖动亮度时每次都 new Timer 会造成明显卡顿。
            if (_timer is not null) return;

            _timer = new System.Threading.Timer(_ => Flush(), null, 800, Timeout.Infinite);
        }
    }

    private static void Flush()
    {
        string? pending;
        lock (Gate)
        {
            pending = Pending;
            Pending = null;
            _timer?.Dispose();
            _timer = null;
        }

        if (pending is not null) WriteJson(pending);
    }

    private static readonly object Gate = new();
    private static string? Pending;
    private static System.Threading.Timer? _timer;
}
