using BetterScene.Core;
using BetterScene.Core.Displays;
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

/// <summary>壁纸列表里的一行。</summary>
public sealed class WallpaperEntry
{
    public int Index { get; init; }
    public string Display { get; init; } = string.Empty;

    /// <summary>列表左边的序号（"1." / "2."）。</summary>
    public string Marker { get; init; } = string.Empty;
}

/// <summary>
/// 场景页：只管「浅色/深色各自用什么主题和壁纸」。
///
/// 壁纸可以只配「全部显示器」一套，也可以给某台显示器单独配一套
/// （「适用范围」下拉）。轮换设置作用于当前选中的那一个范围。
/// </summary>
public sealed partial class ScenesPage : Page
{
    private bool _syncing;

    /// <summary>当前选中的壁纸适用范围：空串 = 全部显示器，否则是显示器 Id。</summary>
    private string _lightTarget = string.Empty;
    private string _darkTarget = string.Empty;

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
        UseThemeFileSwitch.IsOn = App.Settings.UseThemeFiles;

        _syncing = true;
        ReloadThemeLists();
        PopulateTargets(SystemTheme.Light);
        PopulateTargets(SystemTheme.Dark);
        _syncing = false;

        RefreshSetView(SystemTheme.Light);
        RefreshSetView(SystemTheme.Dark);
    }

    // ---------------- 取值范围 ----------------

    private void PopulateTargets(SystemTheme theme)
    {
        ComboBox box = TargetBoxFor(theme);
        string current = TargetFor(theme);

        box.Items.Clear();
        box.Items.Add(new ComboBoxItem { Content = "全部显示器", Tag = string.Empty });

        foreach (DisplayTarget target in DisplayBus.Current)
        {
            box.Items.Add(new ComboBoxItem { Content = DescribeTarget(target), Tag = target.Id });
        }

        ComboBoxItem? match = box.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => (string?)item.Tag == current);

        // 选中的显示器被拔掉了：退回"全部"。
        if (match is null)
        {
            SetTarget(theme, string.Empty);
            match = (ComboBoxItem)box.Items[0];
        }

        box.SelectedItem = match;
    }

    private static string DescribeTarget(DisplayTarget target)
    {
        string name = !string.IsNullOrWhiteSpace(target.FriendlyName) ? target.FriendlyName
            : !string.IsNullOrWhiteSpace(target.Model) ? target.Model
            : target.GdiName;

        return $"{name} ({target.GdiName})";
    }

    private void OnLightTargetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;

        SetTarget(SystemTheme.Light, SelectedTarget(LightWallpaperTargetBox));
        RefreshSetView(SystemTheme.Light);
    }

    private void OnDarkTargetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;

        SetTarget(SystemTheme.Dark, SelectedTarget(DarkWallpaperTargetBox));
        RefreshSetView(SystemTheme.Dark);
    }

    private static string SelectedTarget(ComboBox box) =>
        (box.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty;

    private string TargetFor(SystemTheme theme) =>
        theme == SystemTheme.Dark ? _darkTarget : _lightTarget;

    private void SetTarget(SystemTheme theme, string id)
    {
        if (theme == SystemTheme.Dark) _darkTarget = id;
        else _lightTarget = id;
    }

    private ComboBox TargetBoxFor(SystemTheme theme) =>
        theme == SystemTheme.Dark ? DarkWallpaperTargetBox : LightWallpaperTargetBox;

    // ---------------- 集合解析 ----------------

    private static SceneWallpapers SceneFor(SystemTheme theme) => App.Settings.WallpapersFor(theme);

    /// <summary>列表里展示的集合：该屏没有独立配置时显示"全部"那一套。</summary>
    private static WallpaperSet DisplaySet(SystemTheme theme, string target)
    {
        SceneWallpapers scene = SceneFor(theme);
        return target.Length == 0 ? scene.All : scene.For(target);
    }

    /// <summary>
    /// 要写入的集合。第一次给某台屏配置时，以"全部"的当前配置为起点建一份覆盖——
    /// 这样用户是从现状开始改，而不是从空白开始。
    /// </summary>
    private static WallpaperSet EditableSet(SystemTheme theme, string target)
    {
        SceneWallpapers scene = SceneFor(theme);
        if (target.Length == 0) return scene.All;

        if (!scene.ByDisplay.TryGetValue(target, out WallpaperSet? set))
        {
            set = Clone(scene.All);
            scene.ByDisplay[target] = set;
        }

        return set;
    }

    private static WallpaperSet Clone(WallpaperSet source) => new()
    {
        Items = new List<string>(source.Items),
        Rotate = source.Rotate,
        IntervalMinutes = source.IntervalMinutes,
        Order = source.Order,
        Cursor = source.Cursor,
        LastChangeUtc = source.LastChangeUtc,
    };

    private ListView ListFor(SystemTheme theme) => theme == SystemTheme.Dark ? DarkWallpaperList : LightWallpaperList;

    private ToggleSwitch RotateFor(SystemTheme theme) => theme == SystemTheme.Dark ? DarkRotateSwitch : LightRotateSwitch;

    private ComboBox IntervalFor(SystemTheme theme) => theme == SystemTheme.Dark ? DarkIntervalBox : LightIntervalBox;

    private ComboBox OrderFor(SystemTheme theme) => theme == SystemTheme.Dark ? DarkOrderBox : LightOrderBox;

    private Button FollowAllFor(SystemTheme theme) => theme == SystemTheme.Dark ? DarkFollowAllButton : LightFollowAllButton;

    // ---------------- 列表 ----------------

    /// <summary>列表行：标出序号，标出"当前"与已经不存在的那张。</summary>
    private static List<WallpaperEntry> BuildEntries(WallpaperSet set)
    {
        string? current = WallpaperRotation.Current(set);
        var entries = new List<WallpaperEntry>(set.Items.Count);

        for (int i = 0; i < set.Items.Count; i++)
        {
            string path = set.Items[i];
            bool exists = File.Exists(path);
            bool isCurrent = exists && string.Equals(path, current, StringComparison.OrdinalIgnoreCase);

            string display = Path.GetFileName(path);
            if (!exists) display += "（文件不存在）";
            if (isCurrent) display += "（当前）";

            entries.Add(new WallpaperEntry
            {
                Index = i,
                Display = display,
                Marker = $"{i + 1}.",
            });
        }

        return entries;
    }

    private void RefreshSetView(SystemTheme theme)
    {
        WallpaperSet set = DisplaySet(theme, TargetFor(theme));

        ListFor(theme).ItemsSource = BuildEntries(set);

        _syncing = true;
        try
        {
            RotateFor(theme).IsOn = set.Rotate;
            PopulateIntervals(IntervalFor(theme), set.IntervalMinutes);
            PopulateOrders(OrderFor(theme), set.Order);
        }
        finally
        {
            _syncing = false;
        }

        IntervalFor(theme).IsEnabled = set.Rotate;
        OrderFor(theme).IsEnabled = set.Rotate;

        bool overridden = SceneFor(theme).HasOverride(TargetFor(theme));
        FollowAllFor(theme).IsEnabled = overridden;
    }

    private static void PopulateIntervals(ComboBox box, int minutes)
    {
        box.Items.Clear();

        foreach ((string label, int value) in WallpaperRotation.IntervalOptions)
        {
            box.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        }

        ComboBoxItem? match = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag is int m && m == minutes);

        // 配置里可能是选项之外的数值，补一条保证能选中。
        if (match is null)
        {
            match = new ComboBoxItem { Content = $"{minutes} 分钟", Tag = minutes };
            box.Items.Add(match);
        }

        box.SelectedItem = match;
    }

    private static void PopulateOrders(ComboBox box, string order)
    {
        box.Items.Clear();
        box.Items.Add(new ComboBoxItem { Content = "按顺序", Tag = WallpaperRotation.OrderSequential });
        box.Items.Add(new ComboBoxItem { Content = "随机", Tag = WallpaperRotation.OrderShuffle });

        bool shuffle = string.Equals(order, WallpaperRotation.OrderShuffle, StringComparison.OrdinalIgnoreCase);
        box.SelectedIndex = shuffle ? 1 : 0;
    }

    private static int SelectedInterval(ComboBox box) =>
        (box.SelectedItem as ComboBoxItem)?.Tag is int minutes ? minutes : 30;

    private static string SelectedOrder(ComboBox box) =>
        (box.SelectedItem as ComboBoxItem)?.Tag as string ?? WallpaperRotation.OrderSequential;

    // ---------------- 添加 / 移除 / 换一张 ----------------

    private void OnAddLightWallpapers(object sender, RoutedEventArgs e) => _ = AddWallpapersAsync(SystemTheme.Light);

    private void OnAddDarkWallpapers(object sender, RoutedEventArgs e) => _ = AddWallpapersAsync(SystemTheme.Dark);

    private async Task AddWallpapersAsync(SystemTheme theme)
    {
        try
        {
            IReadOnlyList<string> picked = await PickManyAsync();
            if (picked.Count == 0) return;

            WallpaperSet set = EditableSet(theme, TargetFor(theme));
            bool added = false;

            foreach (string path in picked)
            {
                if (set.Items.Any(existing => string.Equals(existing, path, StringComparison.OrdinalIgnoreCase))) continue;

                set.Items.Add(path);
                added = true;
            }

            if (!added) return;

            App.SaveSettings();
            RefreshSetView(theme);
            ApplyFor(theme);
        }
        catch (Exception ex)
        {
            // async void 的异常没有调用方能接住，不处理会直接终结进程。
            Log.Error(ex, "add wallpapers failed");
        }
    }

    private void OnRemoveLightWallpaper(object sender, RoutedEventArgs e) => RemoveWallpaper(SystemTheme.Light, sender);

    private void OnRemoveDarkWallpaper(object sender, RoutedEventArgs e) => RemoveWallpaper(SystemTheme.Dark, sender);

    private void RemoveWallpaper(SystemTheme theme, object sender)
    {
        if (sender is not Button button || button.Tag is not int index) return;

        WallpaperRotation.RemoveAt(EditableSet(theme, TargetFor(theme)), index);

        App.SaveSettings();
        RefreshSetView(theme);
        ApplyFor(theme);
    }

    private void OnNextLightWallpaper(object sender, RoutedEventArgs e) => NextWallpaper(SystemTheme.Light);

    private void OnNextDarkWallpaper(object sender, RoutedEventArgs e) => NextWallpaper(SystemTheme.Dark);

    private void NextWallpaper(SystemTheme theme)
    {
        if (!WallpaperRotation.Advance(EditableSet(theme, TargetFor(theme)), DateTime.UtcNow)) return;

        App.SaveSettings();
        RefreshSetView(theme);

        // 只换壁纸，不动明暗与主题文件。
        App.Main?.ApplyWallpaperRotation(theme);
    }

    private void OnFollowAllLight(object sender, RoutedEventArgs e) => FollowAll(SystemTheme.Light);

    private void OnFollowAllDark(object sender, RoutedEventArgs e) => FollowAll(SystemTheme.Dark);

    /// <summary>丢掉这台屏的独立配置，改用「全部显示器」的那一套。</summary>
    private void FollowAll(SystemTheme theme)
    {
        string target = TargetFor(theme);
        if (target.Length == 0) return;

        SceneFor(theme).ByDisplay.Remove(target);

        SetTarget(theme, string.Empty);
        _syncing = true;
        TargetBoxFor(theme).SelectedIndex = 0;
        _syncing = false;

        App.SaveSettings();
        RefreshSetView(theme);
        ApplyFor(theme);
    }

    // ---------------- 轮换设置 ----------------

    private void OnLightRotateToggled(object sender, RoutedEventArgs e) => OnRotateToggled(SystemTheme.Light);

    private void OnDarkRotateToggled(object sender, RoutedEventArgs e) => OnRotateToggled(SystemTheme.Dark);

    private void OnRotateToggled(SystemTheme theme)
    {
        if (_syncing) return;

        WallpaperSet set = EditableSet(theme, TargetFor(theme));
        set.Rotate = RotateFor(theme).IsOn;

        // 刚打开轮换时把基准时间设为现在：先保持当前这张，一个间隔之后再换。
        if (set.Rotate && string.IsNullOrWhiteSpace(set.LastChangeUtc))
        {
            set.LastChangeUtc = DateTime.UtcNow.ToString("O");
        }

        IntervalFor(theme).IsEnabled = set.Rotate;
        OrderFor(theme).IsEnabled = set.Rotate;

        App.SaveSettings();
    }

    private void OnLightIntervalChanged(object sender, SelectionChangedEventArgs e) => OnIntervalChanged(SystemTheme.Light);

    private void OnDarkIntervalChanged(object sender, SelectionChangedEventArgs e) => OnIntervalChanged(SystemTheme.Dark);

    private void OnIntervalChanged(SystemTheme theme)
    {
        if (_syncing) return;

        WallpaperSet set = EditableSet(theme, TargetFor(theme));
        set.IntervalMinutes = SelectedInterval(IntervalFor(theme));

        // 间隔改了就从现在重新计时，免得刚改完立刻被判定到期。
        if (set.Rotate) set.LastChangeUtc = DateTime.UtcNow.ToString("O");

        App.SaveSettings();
    }

    private void OnLightOrderChanged(object sender, SelectionChangedEventArgs e) => OnOrderChanged(SystemTheme.Light);

    private void OnDarkOrderChanged(object sender, SelectionChangedEventArgs e) => OnOrderChanged(SystemTheme.Dark);

    private void OnOrderChanged(SystemTheme theme)
    {
        if (_syncing) return;

        EditableSet(theme, TargetFor(theme)).Order = SelectedOrder(OrderFor(theme));
        App.SaveSettings();
    }

    // ---------------- 主题文件 ----------------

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

    /// <summary>壁纸集合变了以后立刻重放当前场景（集合空了会回退到主题文件自带的壁纸）。</summary>
    private static void ApplyFor(SystemTheme theme)
    {
        if ((App.SceneTheme ?? ThemeSwitcher.Current) != theme) return;
        App.Main?.SwitchScene(theme);
    }

    // ---------------- 文件选择 ----------------

    private async Task<IReadOnlyList<string>> PickManyAsync()
    {
        try
        {
            // App.Main 在某些启动顺序下可能还没就绪，直接解引用会 NRE。
            if (App.Main is null) return Array.Empty<string>();

            var picker = new FileOpenPicker();
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Main));

            picker.SuggestedStartLocation = PickerLocationId.PicturesLibrary;
            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");
            picker.FileTypeFilter.Add(".png");
            picker.FileTypeFilter.Add(".bmp");
            picker.FileTypeFilter.Add(".webp");

            var files = await picker.PickMultipleFilesAsync();
            return files is null ? Array.Empty<string>() : files.Select(f => f.Path).ToList();
        }
        catch (Exception ex)
        {
            // 未打包应用里 FileOpenPicker 需要显式 Initialize，
            // 初始化失败会抛 COMException，这里降级为"未选择"。
            Log.Warn($"file picker failed: {ex.Message}");
            return Array.Empty<string>();
        }
    }

    private void OnApplyLight(object sender, RoutedEventArgs e) => App.Main?.SwitchScene(SystemTheme.Light);

    private void OnApplyDark(object sender, RoutedEventArgs e) => App.Main?.SwitchScene(SystemTheme.Dark);
}