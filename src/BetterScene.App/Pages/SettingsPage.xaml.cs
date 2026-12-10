using BetterScene.App.Services;
using BetterScene.Core;
using BetterScene.Core.Displays;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BetterScene.App.Pages;

/// <summary>
/// 设置页：只放「外观、启动、数据、关于」这类程序级设置。
///
/// 亮度相关（滚轮、悬浮窗）已移到「输入」页，
/// 自动切换已移到「自动切换」页 —— 这里不再重复。
/// </summary>
public sealed partial class SettingsPage : Page
{
    private bool _syncing;

    public SettingsPage()
    {
        InitializeComponent();

        // 页面缓存：切换导航时不重建整页。
        // 概览页要建多张 SettingsExpander、显示器页要跑能力探测，
        // 每次切回来都重建会明显卡顿。
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
        Loaded += (_, _) => Load();
        ActualThemeChanged += (_, _) => ApplyAboutIcon();
    }

    /// <summary>关于页图标。彩色 Fluent 图标，不需要按明暗切换。</summary>
    private void ApplyAboutIcon()
    {
        if (AboutIcon is null) return;

        AboutIcon.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(
            new Uri("ms-appx:///Assets/AppIcon.png"));
    }

    private void Load()
    {
        _syncing = true;

        ProductNameText.Text = ProductInfo.DisplayName;
        ProductVersionText.Text = ProductInfo.VersionLabel;
        ApplyAboutIcon();

        SelectByTag(ThemeBox, App.Settings.Theme);
        SelectByTag(BackdropBox, App.Settings.BackdropStyle);
        SelectByTag(CloseBehaviorBox, App.Settings.CloseBehavior);

        StartupSwitch.IsOn = App.Settings.StartWithWindows;
        StartMinimizedSwitch.IsOn = App.Settings.StartMinimized;
        FixTaskbarSwitch.IsOn = App.Settings.FixSecondaryTaskbar;
        TrayIconSwitch.IsOn = App.Settings.ShowTrayIcon;
        OsdPercentSwitch.IsOn = App.Settings.OsdShowPercent;
        AcceleratorBox.Text = App.Settings.GitHubAccelerator;
        DataDirText.Text = AppPaths.DataDir;

        BuildMiniAutoHideList();
        BuildUpdateIntervalList();

        AutoCheckUpdateSwitch.IsOn = App.Settings.AutoCheckUpdate;
        CheckOnStartupSwitch.IsOn = App.Settings.UpdateCheckOnStartup;
        AutoInstallSwitch.IsOn = App.Settings.UpdateAutoInstall;
        SuppressNotifySwitch.IsOn = App.Settings.UpdateSuppressNotifications;

        SyncUpdateOptionStates();

        _syncing = false;

        if (!_updateHooked && App.Updates is { } updates)
        {
            _updateHooked = true;
            updates.StateChanged += OnUpdateStateChanged;
        }

        if (App.Updates is { } coordinator)
        {
            ApplyUpdateState(coordinator.State);
        }
    }

    private bool _updateHooked;

    /// <summary>更新检查间隔的可选项。</summary>
    private static readonly (string Label, int Hours)[] UpdateIntervalOptions =
    {
        ("每次启动", 0),
        ("每天", 24),
        ("3 天", 72),
        ("7 天", 168),
        ("30 天", 720),
    };

    private void BuildUpdateIntervalList()
    {
        UpdateIntervalBox.Items.Clear();

        int current = App.Settings.UpdateCheckIntervalHours;
        int selected = 3;

        for (int i = 0; i < UpdateIntervalOptions.Length; i++)
        {
            (string label, int hours) = UpdateIntervalOptions[i];
            UpdateIntervalBox.Items.Add(new ComboBoxItem { Content = label, Tag = hours });
            if (hours == current) selected = i;
        }

        UpdateIntervalBox.SelectedIndex = selected;
    }

    /// <summary>
    /// 「启动时检查 / 自动安装 / 不显示通知 / 检查频率」只在自动检查开启时才有意义，
    /// 关掉时置灰，避免用户以为设了却没生效。
    /// </summary>
    private void SyncUpdateOptionStates()
    {
        bool on = AutoCheckUpdateSwitch.IsOn;

        CheckOnStartupSwitch.IsEnabled = on;
        AutoInstallSwitch.IsEnabled = on;
        UpdateIntervalBox.IsEnabled = on;
        SuppressNotifySwitch.IsEnabled = on;
    }

    private void OnAutoCheckUpdateToggled(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        if (AutoCheckUpdateSwitch is null) return;

        App.Settings.AutoCheckUpdate = AutoCheckUpdateSwitch.IsOn;
        SettingsStore.SaveDeferred(App.Settings);

        SyncUpdateOptionStates();
        App.Updates?.Refresh();
    }

    private void OnUpdateOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;

        App.Settings.UpdateCheckOnStartup = CheckOnStartupSwitch.IsOn;
        App.Settings.UpdateAutoInstall = AutoInstallSwitch.IsOn;
        App.Settings.UpdateSuppressNotifications = SuppressNotifySwitch.IsOn;

        SettingsStore.SaveDeferred(App.Settings);

        SyncUpdateOptionStates();
        App.Updates?.Refresh();
    }

    private void OnUpdateIntervalChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        if (UpdateIntervalBox.SelectedItem is not ComboBoxItem item) return;

        if (item.Tag is not int hours) return;

        App.Settings.UpdateCheckIntervalHours = hours;
        SettingsStore.SaveDeferred(App.Settings);

        App.Updates?.Refresh();
    }

    /// <summary>面板自动收起的可选时长。</summary>
    private static readonly (string Label, int Ms)[] MiniAutoHideOptions =
    {
        ("不自动收起", 0),
        ("3 秒", 3000),
        ("6 秒", 6000),
        ("10 秒", 10000),
        ("30 秒", 30000),
    };

    private void BuildMiniAutoHideList()
    {
        MiniAutoHideBox.Items.Clear();

        int current = App.Settings.MiniPanelAutoHideMs;

        foreach ((string label, int ms) in MiniAutoHideOptions)
        {
            MiniAutoHideBox.Items.Add(new ComboBoxItem { Content = label, Tag = ms });
        }

        // 配置里可能是选项之外的数值，补一条保证能选中。
        if (MiniAutoHideOptions.All(o => o.Ms != current))
        {
            MiniAutoHideBox.Items.Add(new ComboBoxItem
            {
                Content = $"{current / 1000.0:0.#} 秒",
                Tag = current,
            });
        }

        foreach (var item in MiniAutoHideBox.Items)
        {
            if (item is ComboBoxItem cbi && cbi.Tag is int ms && ms == current)
            {
                MiniAutoHideBox.SelectedItem = cbi;
                break;
            }
        }
    }

    private void OnMiniAutoHideChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        if ((MiniAutoHideBox.SelectedItem as ComboBoxItem)?.Tag is not int ms) return;

        App.Settings.MiniPanelAutoHideMs = ms;
        SettingsStore.SaveDeferred(App.Settings);

        // 立刻应用，不必等下次打开面板。
        App.Main?.ApplyFlyoutAutoHide();
    }

    private static void SelectByTag(ComboBox box, string tag)
    {
        foreach (var item in box.Items)
        {
            if (item is ComboBoxItem cbi && (string?)cbi.Tag == tag)
            {
                box.SelectedItem = cbi;
                return;
            }
        }

        // 旧配置里可能还留着已经移除的档位（AcrylicThin / MicaAlt），
        // 选不中任何一项会让下拉框显示空白，这里回退到相邻的有效档位。
        string fallback = tag switch
        {
            "AcrylicThin" => "Acrylic",
            "MicaAlt" => "Mica",
            _ => "Acrylic",
        };

        foreach (var item in box.Items)
        {
            if (item is ComboBoxItem cbi && (string?)cbi.Tag == fallback)
            {
                box.SelectedItem = cbi;
                return;
            }
        }
    }

    private static string? SelectedTag(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string;

    private void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;

        string tag = SelectedTag(ThemeBox) ?? "default";
        App.Settings.Theme = tag;
        App.SaveSettings();
        App.ApplyTheme(tag);
    }

    private void OnBackdropChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;

        string tag = SelectedTag(BackdropBox) ?? "Acrylic";
        App.Settings.BackdropStyle = tag;
        App.SaveSettings();
        App.Main?.ApplyBackdrop(tag);
    }

    private void OnCloseBehaviorChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;

        App.Settings.CloseBehavior = SelectedTag(CloseBehaviorBox) ?? "tray";
        App.SaveSettings();
    }

    private void OnStartupToggled(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;

        App.Settings.StartWithWindows = StartupSwitch.IsOn;
        App.SaveSettings();
        StartupService.Set(StartupSwitch.IsOn, "--minimized");
    }

    private void OnStartMinimizedToggled(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;

        App.Settings.StartMinimized = StartMinimizedSwitch.IsOn;
        App.SaveSettings();
    }

    private void OnFixTaskbarToggled(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;

        App.Settings.FixSecondaryTaskbar = FixTaskbarSwitch.IsOn;
        TaskbarRefresh.RebuildSecondaryEnabled = FixTaskbarSwitch.IsOn;
        App.SaveSettings();
    }

    // ---------------- 更新 ----------------

    private void OnAcceleratorChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncing) return;

        App.Settings.GitHubAccelerator = AcceleratorBox.Text.Trim();
        SettingsStore.SaveDeferred(App.Settings);
    }

    private void OnUpdateStateChanged(UpdateState state) => ApplyUpdateState(state);

    private void ApplyUpdateState(UpdateState state)
    {
        UpdateVersionText.Text = $"v{UpdateService.CurrentVersion()}";

        string lastChecked = FormatLastChecked(state.LastCheckedUtc);
        string checkedSuffix = string.IsNullOrEmpty(lastChecked) ? string.Empty : $" · 上次检查 {lastChecked}";

        bool checking = state.Stage == UpdateStage.Checking;
        bool downloading = state.Stage == UpdateStage.Downloading;
        bool installing = state.Stage == UpdateStage.Installing;

        UpdateCheckingRing.IsActive = checking;
        UpdateCheckingRing.Visibility = checking ? Visibility.Visible : Visibility.Collapsed;
        CheckUpdateButton.IsEnabled = !checking && !downloading && !installing;

        UpdateProgressBar.Visibility = downloading ? Visibility.Visible : Visibility.Collapsed;
        if (downloading) UpdateProgressBar.Value = Math.Clamp(state.Progress * 100, 0, 100);

        switch (state.Stage)
        {
            case UpdateStage.Checking:
                UpdateSummaryCard.Description = "正在检查 GitHub Releases…";
                ApplyUpdateButton.Visibility = Visibility.Collapsed;
                break;

            case UpdateStage.Available when state.Info.HasUpdate:
                UpdateSummaryCard.Description = string.IsNullOrEmpty(state.ErrorMessage)
                    ? $"发现新版本 v{state.Info.LatestVersion}{checkedSuffix}"
                    : $"发现新版本 v{state.Info.LatestVersion}（{state.ErrorMessage}）";
                ApplyUpdateButton.Content = "立即更新";
                ApplyUpdateButton.IsEnabled = true;
                ApplyUpdateButton.Visibility = Visibility.Visible;
                break;

            case UpdateStage.Downloading when state.Info.HasUpdate:
                UpdateSummaryCard.Description = $"正在下载 v{state.Info.LatestVersion}… {state.Progress * 100:0}%";
                ApplyUpdateButton.Visibility = Visibility.Collapsed;
                break;

            case UpdateStage.ReadyToInstall when state.Info.HasUpdate:
                UpdateSummaryCard.Description = $"v{state.Info.LatestVersion} 已下载并校验完成，随时可重启安装。";
                ApplyUpdateButton.Content = "重启以更新";
                ApplyUpdateButton.IsEnabled = true;
                ApplyUpdateButton.Visibility = Visibility.Visible;
                break;

            case UpdateStage.Installing:
                UpdateSummaryCard.Description = "正在拉起更新并重启…";
                ApplyUpdateButton.Visibility = Visibility.Collapsed;
                break;

            case UpdateStage.Error:
                UpdateSummaryCard.Description = string.IsNullOrEmpty(state.ErrorMessage)
                    ? $"检查失败{checkedSuffix}"
                    : $"{state.ErrorMessage}{checkedSuffix}";
                ApplyUpdateButton.Visibility = Visibility.Collapsed;
                break;

            default:
                UpdateSummaryCard.Description = string.IsNullOrEmpty(lastChecked)
                    ? "已是最新版本"
                    : $"已是最新版本 · 上次检查 {lastChecked}";
                ApplyUpdateButton.Visibility = Visibility.Collapsed;
                break;
        }

        string skipped = App.Settings.UpdateSkippedVersion;
        if (!string.IsNullOrWhiteSpace(skipped))
        {
            SkippedVersionText.Text = $"v{skipped}";
            SkippedVersionCard.Visibility = Visibility.Visible;
        }
        else
        {
            SkippedVersionCard.Visibility = Visibility.Collapsed;
        }
    }

    private static string FormatLastChecked(string rawUtc)
    {
        if (string.IsNullOrWhiteSpace(rawUtc)) return string.Empty;
        if (!DateTimeOffset.TryParse(rawUtc, null,
            System.Globalization.DateTimeStyles.RoundtripKind, out DateTimeOffset parsed))
        {
            return string.Empty;
        }

        DateTimeOffset local = parsed.ToLocalTime();
        return local.Date == DateTimeOffset.Now.Date
            ? local.ToString("HH:mm")
            : local.ToString("MM-dd HH:mm");
    }

    private async void OnCheckUpdateClick(object sender, RoutedEventArgs e)
    {
        if (App.Updates is { } updates)
        {
            await updates.CheckAsync(manual: true);
        }
    }

    private async void OnApplyUpdateClick(object sender, RoutedEventArgs e)
    {
        if (App.Main is { } main)
        {
            await main.ShowUpdateDialogAsync();
        }
    }

    private void OnClearSkippedClick(object sender, RoutedEventArgs e)
    {
        App.Updates?.ClearSkip();
    }

    private void OnTrayIconToggled(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;

        App.Settings.ShowTrayIcon = TrayIconSwitch.IsOn;
        App.SaveSettings();

        // 立刻应用，不必等下次启动。
        App.Main?.ApplyTrayVisibility();
    }

    private void OnOsdPercentToggled(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;

        App.Settings.OsdShowPercent = OsdPercentSwitch.IsOn;
        App.SaveSettings();
    }
}
