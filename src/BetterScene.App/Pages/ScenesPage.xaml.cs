using BetterScene.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace BetterScene.App.Pages;

public sealed class ThemeOption
{
    public string Path { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;

    public override string ToString() => Name;
}

/// <summary>
/// 场景页：只管「浅色/深色各自用什么主题和壁纸」。
/// 自动切换的规则不在这里，避免一页塞两套心智模型。
/// </summary>
public sealed partial class ScenesPage : Page
{
    private bool _syncing;

    public ScenesPage()
    {
        InitializeComponent();

        // 页面缓存：切换导航时不重建整页。
        // 概览页要建多张 SettingsExpander、显示器页要跑能力探测，
        // 每次切回来都重建会明显卡顿。
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
        Loaded += (_, _) => Load();
    }

    private void Load()
    {
        _syncing = true;

        UseThemeFileSwitch.IsOn = App.Settings.UseThemeFiles;
        ReloadThemeLists();
        LightWallpaperText.Text = Describe(App.Settings.LightWallpaper);
        DarkWallpaperText.Text = Describe(App.Settings.DarkWallpaper);

        _syncing = false;
    }

    private static string Describe(string path) =>
        string.IsNullOrWhiteSpace(path) ? "未设置" : Path.GetFileName(path);

    private void ReloadThemeLists()
    {
        List<ThemeOption> options = BuildOptions();

        Populate(LightThemeBox, options, App.Settings.LightThemeFile);
        Populate(DarkThemeBox, options, App.Settings.DarkThemeFile);
    }

    private static List<ThemeOption> BuildOptions()
    {
        var options = new List<ThemeOption>
        {
            new() { Path = string.Empty, Name = "（不指定）" },
        };

        foreach (string path in ThemeFileService.EnumerateSystemThemes())
        {
            options.Add(new ThemeOption { Path = path, Name = ThemeFileService.QualifiedName(path) });
        }

        return options;
    }

    private static void Populate(ComboBox box, List<ThemeOption> options, string current)
    {
        box.Items.Clear();

        foreach (ThemeOption option in options)
        {
            box.Items.Add(option);
        }

        ThemeOption? match = options.FirstOrDefault(o =>
            !string.IsNullOrEmpty(current) &&
            string.Equals(o.Path, current, StringComparison.OrdinalIgnoreCase));

        box.SelectedItem = match ?? options[0];
    }

    private void OnRefreshThemes(object sender, RoutedEventArgs e)
    {
        _syncing = true;
        ReloadThemeLists();
        _syncing = false;
    }

    private void OnLightThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        if (LightThemeBox.SelectedItem is not ThemeOption option) return;

        App.Settings.LightThemeFile = option.Path;
        bool switchFlipped = AutoEnableThemeFiles();
        App.SaveSettings();
        ApplyAfterChange(switchFlipped ? null : SystemTheme.Light);
    }

    private void OnDarkThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        if (DarkThemeBox.SelectedItem is not ThemeOption option) return;

        App.Settings.DarkThemeFile = option.Path;
        bool switchFlipped = AutoEnableThemeFiles();
        App.SaveSettings();
        ApplyAfterChange(switchFlipped ? null : SystemTheme.Dark);
    }

    /// <summary>
    /// 选了主题文件就自动开启开关，否则用户会疑惑「选了却没生效」。
    /// 返回是否刚刚把开关打开——打开会影响所有场景，需要重放当前场景。
    /// </summary>
    private bool AutoEnableThemeFiles()
    {
        bool hasTheme = !string.IsNullOrWhiteSpace(App.Settings.LightThemeFile)
                        || !string.IsNullOrWhiteSpace(App.Settings.DarkThemeFile);

        if (!hasTheme || App.Settings.UseThemeFiles) return false;

        App.Settings.UseThemeFiles = true;

        // 程序化改动开关不会再走 Toggled 的处理逻辑，这里自己兜住。
        _syncing = true;
        UseThemeFileSwitch.IsOn = true;
        _syncing = false;

        return true;
    }

    private void OnUseThemeFileToggled(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        App.Settings.UseThemeFiles = UseThemeFileSwitch.IsOn;
        App.SaveSettings();
        ApplyAfterChange(null);
    }

    /// <summary>
    /// 改完场景配置后立即生效。
    ///
    /// <paramref name="changed"/> 传 null 表示这次改动影响所有场景（比如总开关），
    /// 直接重放当前场景；否则只在被改的就是当前显示的场景时才重放，
    /// 免得改浅色场景的壁纸把深色场景也顶掉。
    /// </summary>
    private static void ApplyAfterChange(SystemTheme? changed)
    {
        SystemTheme current = App.SceneTheme ?? ThemeSwitcher.Current;
        if (changed is { } scene && scene != current) return;

        App.Main?.SwitchScene(current);
    }

    private async void OnPickLight(object sender, RoutedEventArgs e)
    {
        try
        {
            string? path = await PickAsync();
            if (path is null) return;

            App.Settings.LightWallpaper = path;
            App.SaveSettings();
            LightWallpaperText.Text = Describe(path);
            ApplyAfterChange(SystemTheme.Light);
        }
        catch (Exception ex)
        {
            // async void 的异常没有调用方能接住，不处理会直接终结进程。
            Log.Error(ex, "pick light wallpaper failed");
        }
    }

    private async void OnPickDark(object sender, RoutedEventArgs e)
    {
        try
        {
            string? path = await PickAsync();
            if (path is null) return;

            App.Settings.DarkWallpaper = path;
            App.SaveSettings();
            DarkWallpaperText.Text = Describe(path);
            ApplyAfterChange(SystemTheme.Dark);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "pick dark wallpaper failed");
        }
    }

    private void OnClearLight(object sender, RoutedEventArgs e)
    {
        App.Settings.LightWallpaper = string.Empty;
        App.SaveSettings();
        LightWallpaperText.Text = "未设置";
        ApplyAfterChange(SystemTheme.Light);
    }

    private void OnClearDark(object sender, RoutedEventArgs e)
    {
        App.Settings.DarkWallpaper = string.Empty;
        App.SaveSettings();
        DarkWallpaperText.Text = "未设置";
        ApplyAfterChange(SystemTheme.Dark);
    }

    private async Task<string?> PickAsync()
    {
        try
        {
            // App.Main 在某些启动顺序下可能还没就绪，直接解引用会 NRE。
            if (App.Main is null) return null;

            var picker = new FileOpenPicker();
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Main));

            picker.SuggestedStartLocation = PickerLocationId.PicturesLibrary;
            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");
            picker.FileTypeFilter.Add(".png");
            picker.FileTypeFilter.Add(".bmp");
            picker.FileTypeFilter.Add(".webp");

            var file = await picker.PickSingleFileAsync();
            return file?.Path;
        }
        catch (Exception ex)
        {
            // 未打包应用里 FileOpenPicker 需要显式 Initialize，
            // 初始化失败会抛 COMException，这里降级为"未选择"。
            Log.Warn($"file picker failed: {ex.Message}");
            return null;
        }
    }

    private void OnApplyLight(object sender, RoutedEventArgs e) => App.Main?.SwitchScene(SystemTheme.Light);

    private void OnApplyDark(object sender, RoutedEventArgs e) => App.Main?.SwitchScene(SystemTheme.Dark);
}
