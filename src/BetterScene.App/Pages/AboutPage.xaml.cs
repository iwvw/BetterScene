using BetterScene.App.Services;
using BetterScene.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BetterScene.App.Pages;

public sealed partial class AboutPage : Page
{
    private bool _syncing;
    private bool _updateHooked;

    private static readonly (string Label, int Hours)[] UpdateIntervalOptions =
    {
        ("每次启动", 0),
        ("每天", 24),
        ("3 天", 72),
        ("7 天", 168),
        ("30 天", 720),
    };

    public AboutPage()
    {
        InitializeComponent();
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
        Loaded += (_, _) => Load();
    }

    private void Load()
    {
        _syncing = true;

        ProductNameText.Text = ProductInfo.DisplayName;
        UpdateVersionText.Text = $"v{UpdateService.CurrentVersion()}";
        AcceleratorBox.Text = App.Settings.GitHubAccelerator;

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
        if (_syncing || AutoCheckUpdateSwitch is null) return;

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
        if (_syncing || UpdateIntervalBox.SelectedItem is not ComboBoxItem { Tag: int hours }) return;

        App.Settings.UpdateCheckIntervalHours = hours;
        SettingsStore.SaveDeferred(App.Settings);
        App.Updates?.Refresh();
    }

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
                UpdateStatusText.Text = "正在检查 GitHub Releases…";
                ApplyUpdateButton.Visibility = Visibility.Collapsed;
                break;

            case UpdateStage.Available when state.Info.HasUpdate:
                UpdateStatusText.Text = string.IsNullOrEmpty(state.ErrorMessage)
                    ? $"发现新版本 v{state.Info.LatestVersion}{checkedSuffix}"
                    : $"发现新版本 v{state.Info.LatestVersion}（{state.ErrorMessage}）";
                ApplyUpdateButton.Content = "立即更新";
                ApplyUpdateButton.IsEnabled = true;
                ApplyUpdateButton.Visibility = Visibility.Visible;
                break;

            case UpdateStage.Downloading when state.Info.HasUpdate:
                UpdateStatusText.Text = $"正在下载 v{state.Info.LatestVersion}… {state.Progress * 100:0}%";
                ApplyUpdateButton.Visibility = Visibility.Collapsed;
                break;

            case UpdateStage.ReadyToInstall when state.Info.HasUpdate:
                UpdateStatusText.Text = $"v{state.Info.LatestVersion} 已下载并校验完成，随时可重启安装。";
                ApplyUpdateButton.Content = "重启以更新";
                ApplyUpdateButton.IsEnabled = true;
                ApplyUpdateButton.Visibility = Visibility.Visible;
                break;

            case UpdateStage.Installing:
                UpdateStatusText.Text = "正在拉起更新并重启…";
                ApplyUpdateButton.Visibility = Visibility.Collapsed;
                break;

            case UpdateStage.Error:
                UpdateStatusText.Text = string.IsNullOrEmpty(state.ErrorMessage)
                    ? $"检查失败{checkedSuffix}"
                    : $"{state.ErrorMessage}{checkedSuffix}";
                ApplyUpdateButton.Visibility = Visibility.Collapsed;
                break;

            default:
                UpdateStatusText.Text = string.IsNullOrEmpty(lastChecked)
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
}
