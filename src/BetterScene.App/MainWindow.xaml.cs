using BetterScene.App.Pages;
using BetterScene.App.Services;
using BetterScene.App.Flyout;
using BetterScene.Core;
using Microsoft.UI;
using System.IO;
using Windows.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using WinRT.Interop;

namespace BetterScene.App;

public sealed partial class MainWindow : Window
{
    private readonly TrayIconService _tray = new();
    private FlyoutWindow? _flyout;
    private IntPtr _hwnd;
    private AppWindow? _appWindow;
    private bool _forceExit;
    private bool _initialPageLoaded;

    /// <summary>
    /// 主窗口隐藏到托盘时记录当前页面类型，显示时据此恢复。
    /// 跨「收起-呼出」循环保留，恢复的是用户离开前的那一页。
    /// </summary>
    private Type? _lastPageType;

    /// <summary>主窗口是否曾经显示过。静默启动的页面释放据此做竞态保护。</summary>
    private bool _everShown;

    /// <summary>最近一次检查到的更新；标题栏按钮和点击更新都用它。</summary>
    private BetterScene.Core.UpdateInfo _pendingUpdate;
    /// <summary>
    /// 上一次真正设置过的任务栏明暗。null 表示还没设置过。
    ///
    /// 不能直接用 bool：它的默认值 false 会和「任务栏是浅色」撞车，
    /// 首次启动若正好是浅色任务栏，幂等判断会把设置整个跳过，
    /// 表现就是应用栏图标和 Alt+Tab 预览里都是错的，要切一次主题才正常。
    public MainWindow()
    {
        InitializeComponent();

        Title = ProductInfo.DisplayName;

        if (AppVersionText is not null)
        {
            AppVersionText.Text = $"v{BetterScene.Core.UpdateService.CurrentVersion()}";
        }

        _hwnd = WindowNative.GetWindowHandle(this);
        _appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(_hwnd));

        WindowChrome.TrackPowerAndDpi(_hwnd);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        // 不要用 Tall：那会让系统把三个控制按钮拉满整个 48px 标题栏，
        // 视觉上又高又挤，和标题、图标不在同一重心上。
        // 用标准高度，按钮就是常规尺寸，垂直居中在标题栏里。
        _appWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Standard;

        AppTitleBar.SizeChanged += (_, _) => UpdateTitleBarPadding();

        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = 880;
            presenter.PreferredMinimumHeight = 600;
        }

        TrySetBackdrop(App.Settings.BackdropStyle);

        _appWindow.Closing += OnAppWindowClosing;

        CreateTray();

        App.ApplyTheme(App.Settings.Theme);

        HookThemeChange();

        NavView.SelectionChanged += NavView_SelectionChanged;
        Activated += OnActivated;

        // 任何指针活动都说明界面在动，刷新活跃时间戳。
        // 只挂一次在根元素上：XAML 的指针事件会从命中的子元素冒泡上来。
        if (Content is UIElement root)
        {
            root.AddHandler(
                UIElement.PointerMovedEvent,
                new Microsoft.UI.Xaml.Input.PointerEventHandler(
                    (_, _) => MemoryTrimmer.Touch(ActivitySources.MainWindow)),
                handledEventsToo: true);
        }

        // 先建好首屏，避免「最小化启动、之后才唤回窗口」时出现空白。
        LoadInitialPage();

        PowerSuspensionState.Resumed += OnSystemResumed;

        // mini 面板也要提前建好并离屏渲染一次：它是懒创建的，
        // 不预热的话「第一次点击」必然要付创建 + 首帧的代价，
        // 工作集被回收过之后尤其明显。
        _ = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _ = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, WarmUpFlyout);
        });
    }

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        LoadInitialPage();
        UpdateTitleBarPadding();

        // 用户回到窗口，刷新活跃时间戳，避免这时被回收工作集造成卡顿。
        MemoryTrimmer.Touch(ActivitySources.MainWindow);

        // 任务栏按钮在窗口首次显示后才创建，构造函数里调 SetIcon 会被丢掉，
        // 表现为应用栏图标和 Alt+Tab 预览里还是默认图标，切一次主题才正常。
        // 这里在窗口真正激活后再补一次。
        if (!_windowIconSettled)
        {
            _windowIconSettled = true;
            ApplyWindowIcon();
        }
    }

    private bool _windowIconSettled;

    /// <summary>
    /// 给系统控制按钮留出右侧空间。
    ///
    /// 标题栏是自定义的，但最小化/最大化/关闭三个按钮仍由系统绘制覆盖在
    /// 客户区右上角。不预留这段宽度，标题栏里的内容（更新按钮等）会被压在
    /// 按钮下面，既看不到也点不到。
    ///
    /// <c>RightInset</c> 是物理像素，要按当前缩放换算回 DIP 才和 XAML 对得上。
    /// </summary>
    private void UpdateTitleBarPadding()
    {
        if (_appWindow is null || RightPaddingColumn is null) return;

        try
        {
            double scale = AppTitleBar.XamlRoot?.RasterizationScale ?? 1.0;
            if (scale <= 0) scale = 1.0;

            RightPaddingColumn.Width = new GridLength(_appWindow.TitleBar.RightInset / scale);
        }
        catch (Exception ex)
        {
            Log.Warn($"update title bar padding failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 首次导航。幂等：只在第一次真正执行。
    /// 之所以要主动调用而不是纯靠 Activated——最小化启动时窗口从不激活，
    /// 那段逻辑要等用户点托盘才跑，首次唤回会闪一下空白。
    /// </summary>
    private void LoadInitialPage()
    {
        if (_initialPageLoaded) return;
        _initialPageLoaded = true;

        var tag = Application.Current.Resources.TryGetValue("BetterScene.LastPage", out object? last) && last is string s ? s : "overview";
        Type pageType = tag switch
        {
            "scenes" => typeof(ScenesPage),
            "auto" => typeof(AutoSwitchPage),
            "displays" => typeof(DisplaysPage),
            "input" => typeof(InputPage),
            "about" => typeof(AboutPage),
            _ => typeof(OverviewPage),
        };

        NavView.SelectedItem = FindMenuItem(tag) ?? NavView.MenuItems[0];
        Navigate(pageType);
    }

    /// <summary>
    /// 任务栏窗口图标（以及 Alt+Tab、标题栏左上角的小图标）由 AppWindow.SetIcon 控制。
    ///
    /// 固定用彩色品牌图标 AppIcon.ico（Fluent Color 日落），不随任务栏明暗反色。
    /// 彩色图标在浅色和深色任务栏上都清晰，Windows 自身的应用也是这个做法。
    /// 只有托盘区域那个小图标才按明暗切换（见 TrayIconService）。
    /// </summary>
    private void ApplyWindowIcon()
    {
        if (_appWindow is null) return;
        if (_windowIconApplied) return;

        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
            if (!File.Exists(path))
            {
                Log.Warn($"window icon missing: {path}");
                return;
            }

            _appWindow.SetIcon(path);
            _windowIconApplied = true;
        }
        catch (Exception ex)
        {
            Log.Warn($"apply window icon failed: {ex.Message}");
        }
    }

    /// <summary>图标是固定的，设一次就够。</summary>
    private bool _windowIconApplied;

    public void ShowAndActivate()
    {
        // 窗口要开始渲染了，先登记活动来源，
        // 否则空闲看门狗可能在用户刚点开的瞬间清工作集，造成首帧卡顿。
        MemoryTrimmer.BeginActivity(ActivitySources.MainWindow);
        _everShown = true;

        // 收起过则页面树已被释放，先按上次类型重建页面。
        EnsureInitialPageLoaded();

        _appWindow?.Show();
        Activate();
        if (_appWindow is not null && _appWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
        {
            presenter.Restore();
        }

        // 窗口刚显示时任务栏按钮才存在，补设一次图标。
        // 延后一拍：Show() 是异步的，立刻调 SetIcon 可能仍然早于按钮创建。
        _ = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            ApplyWindowIcon();
        });

        // 用户回到主窗口，说明短期内不会再点托盘面板；
        // 趁现在把面板预热一次，下次展开就是热的。
        _ = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, WarmUpFlyout);
    }

    public void ApplyThemeToChrome(string theme)
    {
        if (_appWindow is null) return;

        bool dark = App.IsAppDark();
        ElementTheme effective = dark ? ElementTheme.Dark : ElementTheme.Light;

        ApplyCaptionButtonTheme(effective);
        ApplyBrandIcon(effective);
        _tray.ApplyTheme(effective);
        UpdateTrayState();

        ScheduleThemeTrim();
    }

    /// <summary>
    /// 主题切换后安排一次工作集回收。
    ///
    /// 换主题会重绘整棵可视化树：新的画刷、新的字形缓存、
    /// 系统材质（亚克力/Mica）重建、标题栏与任务栏图标重设。
    /// 旧主题那一套资源随即变成垃圾，但它们占的原生页
    /// 不会因为「没人引用」就被系统收回，得主动还。
    ///
    /// 实测切一次主题能让工作集涨几十兆，而在这之前只有
    /// 「窗口隐藏」或「空闲看门狗」才会回收——用快捷键连着切几次主题，
    /// 数字就一直挂着不降。
    ///
    /// 时机不能靠猜：快捷键切场景的实际链路是
    /// <c>ApplyThemeImmediate</c> → 900ms 后才真正写注册表 →
    /// 再 1200ms 后 <c>ThemeRepair</c> 又重绘一次。
    /// 在这里立即计时 2.5 秒会撞上第一次重绘，清早了等于白清。
    /// 所以改成由 <see cref="ThemeSwitcher.Settled"/> 驱动——
    /// 那个事件在整轮切换彻底结束后才发。
    /// </summary>
    private static void ScheduleThemeTrim()
    {
        // 幂等：多次订阅会让一次切换触发多次回收。
        if (_themeTrimHooked) return;
        _themeTrimHooked = true;

        ThemeSwitcher.Settled += OnThemeSettled;
    }

    private static bool _themeTrimHooked;

    private static void OnThemeSettled()
    {
        // 再让出一拍：Settled 触发时修补刚返回，XAML 可能还有一两个
        // 待处理的重绘批次没跑完。
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(600).ConfigureAwait(false);
                MemoryTrimmer.TryTrim("theme switched", force: true);
            }
            catch (Exception ex)
            {
                Log.Warn($"theme trim failed: {ex.Message}");
            }
        });
    }

    /// <summary>
    /// 应用内 logo。改用彩色 Fluent 图标后不需要再按明暗反色，
    /// 彩色图在浅色和深色界面上都清晰。
    /// </summary>
    private void ApplyBrandIcon(ElementTheme theme)
    {
        try
        {
            const string uri = "ms-appx:///Assets/AppIcon.png";

            var next = new BitmapImage(new Uri(uri));
            if (BrandIcon.Source is BitmapImage current && current.UriSource == next.UriSource) return;
            BrandIcon.Source = next;
        }
        catch (Exception ex)
        {
            Log.Warn($"apply brand icon failed: {ex.Message}");
        }
    }

    private void CreateTray()
    {
        _tray.LeftClicked += () => Dispatch(() => ToggleFlyout());
        _tray.OpenRequested += () => Dispatch(ShowAndActivate);
        _tray.PanelRequested += () => Dispatch(() => ToggleFlyout());
        _tray.SettingsRequested += () => Dispatch(() =>
        {
            ShowAndActivate();
            NavView.SelectedItem = NavView.SettingsItem;
            Navigate(typeof(SettingsPage));
        });
        _tray.LightRequested += () => Dispatch(() => SwitchScene(SystemTheme.Light));
        _tray.DarkRequested += () => Dispatch(() => SwitchScene(SystemTheme.Dark));
        _tray.ToggleSceneRequested += () => Dispatch(() => SwitchScene(ThemeSwitcher.Current == SystemTheme.Dark ? SystemTheme.Light : SystemTheme.Dark));
        _tray.AutoSceneToggleRequested += () => Dispatch(() =>
        {
            App.Settings.AutoScene = !App.Settings.AutoScene;
            SettingsStore.SaveDeferred(App.Settings);
            App.ApplyAutoSceneSetting();
        });
        _tray.ExitRequested += () => Dispatch(ExitFromTray);

        _tray.Show(App.Settings.ShowTrayIcon);
        _tray.ApplyTheme(App.IsAppDark() ? ElementTheme.Dark : ElementTheme.Light);

        // 托盘图标可能在 Show 之前就已落地，这里补一次。
        ApplyWindowIcon();
    }

    public void SwitchScene(SystemTheme theme)
    {
        SceneService.Apply(theme);
        UpdateTrayStateFor(theme);

        // 托盘图标不在这里换：ThemeSwitcher 写完注册表并广播后会发 Applied，
        // 托盘自己订阅那个事件。这条链路只有一个来源，不会互相覆盖。
        _flyout?.RefreshThemeFor(theme);
    }

    public void ApplyAutoScene()
    {
        SystemTheme target = ThemeSwitcher.Current;
        SceneService.ApplyWallpaperOnly(target);

        // 注意：这里不碰托盘图标。
        // ApplyAutoScene 会在场景切换的异步窗口内被调用，
        // 此时 ThemeSwitcher.Current 可能还是旧值，会把已经设对的图标覆盖掉。
        if (App.Settings.ShowTrayIcon) UpdateTrayStateFor(target);
        _flyout?.RefreshThemeFor(target);
    }

    public void ToggleFlyout()
    {
        _flyout ??= CreateFlyout();
        _flyout.Toggle();
    }

    /// <summary>
    /// 预热 mini 面板。
    ///
    /// 面板是懒创建的，所以「第一次点击」必然要付创建 + 首帧渲染的代价。
    /// 这里在启动后、以及每次显示器列表变化时提前把它建好并离屏渲染一次，
    /// 让第一次展开和之后的展开一样流畅。
    ///
    /// 内容高度必须在这一刻就是对的：如果面板还是空的（显示器还没探测完），
    /// 缓存下来的高度只有提示文字那么高，真正展开会先滑出一个小窗口
    /// 再被撑开，看起来就是"卡一下"。
    /// </summary>
    public void WarmUpFlyout()
    {
        if (PowerSuspensionState.IsResuming)
        {
            Log.Debug("skip flyout warm up during power resume grace period");
            return;
        }

        // 没有显示器就别预热：此时的测量结果一定是错的。
        if (DisplayBus.Current.Count == 0) return;

        _flyout ??= CreateFlyout();

        _ = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_flyout is null || _flyout.IsVisible) return;
            _flyout.MaybeWarmUp();
        });
    }

    private void OnSystemResumed()
    {
        // 系统唤醒后 3.5 秒（宽限期过后），再安全地为新拓扑执行一次预热
        _ = Task.Delay(3500).ContinueWith(_ =>
        {
            // 睡眠期间如果按计划切过主题，唤醒后任务栏（尤其是副屏）往往还是旧的：
            // 这里补一次"重读注册表 + 重新广播 + 强制重估颜色策略"，把它拉回来。
            ThemeRepair.ReapplyCurrentTheme();

            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (_flyout is null || _flyout.IsVisible) return;
                WarmUpFlyout();
            });
        });
    }

    public void DispatchToggleScene() => Dispatch(() =>
        SwitchScene(ThemeSwitcher.Current == SystemTheme.Dark ? SystemTheme.Light : SystemTheme.Dark));

    public void DispatchToggleFlyout() => Dispatch(ToggleFlyout);

    private FlyoutWindow CreateFlyout()
    {
        var flyout = new FlyoutWindow();
        MemoryTrimmer.SetKeepWarm(true);
        flyout.SettingsRequested += () =>
        {
            ShowAndActivate();
            if (FindMenuItem("overview") is { } overview) NavView.SelectedItem = overview;
            Navigate(typeof(OverviewPage));
        };
        flyout.UpdateRequested += () =>
        {
            if (App.Updates?.State.Stage == UpdateStage.ReadyToInstall)
            {
                App.Updates.RestartToInstall();
                return;
            }
            ShowAndActivate();
            _ = ShowUpdateDialogAsync();
        };
        if (App.Updates is { } updates) flyout.ApplyUpdateState(updates.State);
        return flyout;
    }

    public void RefreshFlyoutTheme()
    {
        _flyout?.RefreshTheme();
        App.Osd?.ApplyTheme();
    }

    public void RefreshFlyoutThemeFor(SystemTheme theme)
    {
        _flyout?.RefreshThemeFor(theme);
        App.Osd?.ApplyThemeFor(theme);
    }

    /// <summary>设置里改了 mini 面板要显示的控制项后调用。</summary>
    public void RefreshFlyoutControls()
    {
        _flyout?.RefreshControls();
    }

    /// <summary>设置里改了自动收起时长后调用。</summary>
    public void ApplyFlyoutAutoHide()
    {
        _flyout?.ApplyAutoHideSetting();
    }

    /// <summary>设置里改了「显示托盘图标」后调用。</summary>
    public void ApplyTrayVisibility()
    {
        _tray.Show(App.Settings.ShowTrayIcon);

        if (App.Settings.ShowTrayIcon)
        {
            UpdateTrayStateFor(App.SceneTheme ?? ThemeSwitcher.Current);
        }
    }

    /// <summary>
    /// 轮换调到下一张后应用它。
    ///
    /// 只换桌面壁纸,不碰明暗与强调色,所以不走 SceneService.Apply。
    /// </summary>
    public void ApplyWallpaperRotation(SystemTheme theme)
    {
        // 排队期间用户可能又切了场景,过期的那张就别再贴上去了。
        if ((App.SceneTheme ?? ThemeSwitcher.Current) != theme) return;

        ThemeSwitcher.ApplySceneWallpapers(App.Settings.WallpapersFor(theme));
    }

    public TrayIconRect? TryGetTrayBounds() => _tray.TryTrayBounds();

    private static readonly SolidColorBrush ReadyPillBrush =
        new(Windows.UI.Color.FromArgb(0xFF, 0x10, 0x7C, 0x10));

    private static readonly SolidColorBrush ReadyPillForeground =
        new(Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));

    private bool _updateDialogOpen;

    private void SetPillAccentTheme()
    {
        UpdatePillSurface.ClearValue(Panel.BackgroundProperty);
        UpdatePillDot.ClearValue(Microsoft.UI.Xaml.Shapes.Shape.FillProperty);
        UpdateButtonText.ClearValue(TextBlock.ForegroundProperty);
    }

    private void SetPillReadyTheme()
    {
        UpdatePillSurface.Background = ReadyPillBrush;
        UpdatePillDot.Fill = ReadyPillForeground;
        UpdateButtonText.Foreground = ReadyPillForeground;
    }

    /// <summary>同步顶栏胶囊与迷你面板的更新提示状态。</summary>
    public void ApplyUpdateState(UpdateState state)
    {
        _pendingUpdate = state.Info;
        _flyout?.ApplyUpdateState(state);

        if (UpdateButton is null || UpdateButtonText is null) return;

        switch (state.Stage)
        {
            case UpdateStage.Available when state.Info.HasUpdate:
                SetPillAccentTheme();
                UpdateButtonText.Text = $"v{state.Info.LatestVersion} 可更新";
                ToolTipService.SetToolTip(UpdateButton, "发现新版本，点击查看更新说明或立即更新");
                UpdateButton.Visibility = Visibility.Visible;
                break;

            case UpdateStage.Downloading when state.Info.HasUpdate:
                SetPillAccentTheme();
                UpdateButtonText.Text = $"下载 {state.Progress * 100:0}%";
                ToolTipService.SetToolTip(UpdateButton, $"正在后台下载 v{state.Info.LatestVersion}");
                UpdateButton.Visibility = Visibility.Visible;
                break;

            case UpdateStage.ReadyToInstall when state.Info.HasUpdate:
                SetPillReadyTheme();
                UpdateButtonText.Text = $"v{state.Info.LatestVersion} 重启更新";
                ToolTipService.SetToolTip(UpdateButton, "新版本已下载就绪，点击重启完成更新");
                UpdateButton.Visibility = Visibility.Visible;
                break;

            case UpdateStage.Installing:
                SetPillReadyTheme();
                UpdateButtonText.Text = "正在重启…";
                UpdateButton.Visibility = Visibility.Visible;
                break;

            default:
                UpdateButton.Visibility = Visibility.Collapsed;
                break;
        }
    }

    public void NotifyUpdateAvailable(BetterScene.Core.UpdateInfo info, bool notify)
    {
        _pendingUpdate = info;
        if (!notify || !App.Settings.ShowTrayIcon) return;

        _tray.ShowNotification(
            $"{ProductInfo.DisplayName} 有新版本",
            $"v{info.LatestVersion} 已发布，点击顶栏胶囊或迷你面板即可更新。");
    }

    public void NotifyUpdateReadyToInstall(BetterScene.Core.UpdateInfo info, bool notify)
    {
        _pendingUpdate = info;
        if (!notify || !App.Settings.ShowTrayIcon) return;

        _tray.ShowNotification(
            $"{ProductInfo.DisplayName} 更新已就绪",
            $"v{info.LatestVersion} 已在后台下载完成，点击胶囊即可重启更新。");
    }

    private async void OnUpdateBadgeClick(object sender, RoutedEventArgs e)
    {
        await ShowUpdateDialogAsync();
    }

    /// <summary>打开统一的更新详情对话框（更新说明 + 立即更新/重启更新/跳过/稍后）。</summary>
    public async Task ShowUpdateDialogAsync()
    {
        if (_updateDialogOpen) return;

        UpdateCoordinator? updates = App.Updates;
        if (updates is null) return;

        UpdateState state = updates.State;
        if (!state.Info.HasUpdate) return;
        if (state.Stage is UpdateStage.Downloading or UpdateStage.Installing) return;

        _updateDialogOpen = true;
        try
        {
            bool ready = state.Stage == UpdateStage.ReadyToInstall;
            string? notes = SummarizeReleaseNotes(state.Info.Notes);
            string body = $"当前版本 v{UpdateService.CurrentVersion()} → 最新版本 v{state.Info.LatestVersion}\n\n"
                        + (notes is null ? string.Empty : notes + "\n\n")
                        + (ready
                            ? "安装包已在后台下载并校验完成，点击「立即重启更新」即可完成升级。"
                            : "更新将下载安装包并自动重启应用，配置与场景规则不会丢失。");

            var dialog = new ContentDialog
            {
                Title = ready ? "更新已就绪" : "发现新版本",
                Content = new ScrollViewer
                {
                    MaxHeight = 360,
                    Content = new TextBlock
                    {
                        Text = body,
                        TextWrapping = TextWrapping.Wrap,
                    },
                },
                PrimaryButtonText = ready ? "立即重启更新" : "立即更新",
                SecondaryButtonText = ready ? null : "跳过此版本",
                CloseButtonText = "稍后",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = Content.XamlRoot,
            };

            ContentDialogResult result = await dialog.ShowAsync();

            if (result == ContentDialogResult.Secondary && !ready)
            {
                updates.SkipVersion(state.Info.LatestVersion);
                return;
            }

            if (result != ContentDialogResult.Primary) return;

            bool ok = await updates.StartManualUpdateAsync();
            if (!ok)
            {
                var errDialog = new ContentDialog
                {
                    Title = "更新失败",
                    Content = "下载或校验更新包失败，请检查网络或下载加速设置后重试。",
                    CloseButtonText = "知道了",
                    XamlRoot = Content.XamlRoot,
                };
                await errDialog.ShowAsync();
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"update dialog failed: {ex.Message}");
        }
        finally
        {
            _updateDialogOpen = false;
        }
    }

    private static string? SummarizeReleaseNotes(string? notes)
    {
        if (string.IsNullOrWhiteSpace(notes)) return null;

        string[] lines = notes.Replace("\r\n", "\n").Split('\n');
        var kept = new List<string>();
        int chars = 0;

        foreach (string raw in lines)
        {
            string line = raw.TrimEnd();
            if (line.StartsWith("## 产物下载", StringComparison.Ordinal)
                || line.StartsWith("### 实测", StringComparison.Ordinal)
                || line.StartsWith("---", StringComparison.Ordinal))
            {
                break;
            }

            if (line.Length == 0 && kept.Count == 0) continue;

            kept.Add(line);
            chars += line.Length;

            if (chars > 600)
            {
                kept.Add("…");
                break;
            }
        }

        string text = string.Join("\n", kept).Trim();
        return text.Length == 0 ? null : text;
    }

    /// <summary>供设置页/外部同步胶囊状态。</summary>
    public void SyncUpdateBadge(BetterScene.Core.UpdateInfo info)
    {
        if (App.Updates is { } updates) ApplyUpdateState(updates.State);
    }

    public void ReportDisplayState(int count)
    {
        // 显示器列表变了，卡片数量跟着变。之前预热时可能还是空面板，
        // 缓存的高度只有提示文字那么高，真正展开会先滑出一个小窗口
        // 再被撑开。这里重新预热一次，让缓存的高度和内容对上。
        _ = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, WarmUpFlyout);

        // 状态药丸已移除，这里只负责托盘提示。
        if (!App.Settings.ShowTrayIcon) return;

        if (count == 0)
        {
            _tray.UpdateState(TrayState.Error, "未检测到显示器");
            return;
        }

        int controllable = DisplayBus.Current.Count(t => t.Backend != Core.Displays.DisplayBackend.None);
        _tray.UpdateState(TrayState.Ready, $"{count} 台显示器 · 可控 {controllable}");
    }

    public void ReportDisplayFailure(string reason)
    {
        Log.Warn($"display service failed: {reason}");
        _tray.UpdateState(TrayState.Error, "显示器不可用");
    }

    private void UpdateTrayState()
    {
        UpdateTrayStateFor(ThemeSwitcher.Current);
    }

    private void UpdateTrayStateFor(SystemTheme theme)
    {
        _tray.UpdateState(TrayState.Ready, theme == SystemTheme.Dark ? "深色" : "浅色");
        _tray.UpdateThemeChecks(theme);
    }

    public void ApplyThemeToChromeForScene(SystemTheme theme)
    {
        ElementTheme effective = theme == SystemTheme.Dark ? ElementTheme.Dark : ElementTheme.Light;

        _tray.ApplyTheme(effective);
        ApplyCaptionButtonTheme(effective);
        ApplyBrandIcon(effective);
        UpdateTrayStateFor(theme);

        ScheduleThemeTrim();
    }

    public void ApplyBackdrop(string style)
    {
        TrySetBackdrop(style);

        // mini 面板和 OSD 必须一起换，否则会出现"主窗口是 Mica、面板还是亚克力"的错位。
        _flyout?.ApplyBackdrop(style);
        App.Osd?.ApplyBackdrop(style);

        // 换材质会销毁并重建 SystemBackdrop（亚克力/Mica 各自一整块合成表面），
        // 旧的那块随即变成几十兆的原生资源，同样需要主动还回去。
        ScheduleThemeTrim();
    }

    private void TrySetBackdrop(string style)
    {
        try
        {
            SystemBackdrop = BackdropFactory.Create(style);
            ApplySolidBackground(style);
        }
        catch (Exception ex)
        {
            Log.Warn($"apply backdrop failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 只刷新根背景色，不碰 SystemBackdrop。
    /// 主题切换时调用——重建 SystemBackdrop 会和窗口现有的合成层冲突，直接崩进程。
    /// </summary>
    private void ApplySolidBackground(string style)
    {
        RootGrid.Background = BackdropFactory.IsSolid(style)
            ? (Brush)Application.Current.Resources["SolidBackgroundFillColorBaseBrush"]
            : new SolidColorBrush(Colors.Transparent);
    }

    private object? FindMenuItem(string tag)
    {
        foreach (var item in NavView.MenuItems)
        {
            if (item is NavigationViewItem nvi && (string)nvi.Tag == tag) return nvi;
        }
        return null;
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.IsSettingsSelected)
        {
            Navigate(typeof(SettingsPage));
            return;
        }

        if (args.SelectedItem is not NavigationViewItem item) return;

        Type type = (string)item.Tag switch
        {
            "scenes" => typeof(ScenesPage),
            "auto" => typeof(AutoSwitchPage),
            "displays" => typeof(DisplaysPage),
            "input" => typeof(InputPage),
            "about" => typeof(AboutPage),
            _ => typeof(OverviewPage),
        };

        Navigate(type);
    }

    private void Navigate(Type pageType)
    {
        // ReleasePageContent() 会将 NavFrame.Content 置为 null，但 WinUI 3 不会清空
        // CurrentSourcePageType；必须同时检查 Content is not null，否则切回同类型页面时
        // 会直接提前返回导致右侧内容区白屏/空白。
        if (NavFrame.Content is not null && NavFrame.CurrentSourcePageType == pageType) return;

        // 用 SuppressNavigationTransitionInfo 而不是 EntranceNavigationTransitionInfo：
        // 后者会跑一个 300ms 的滑入动画，期间页面还要完成首次布局，
        // 在概览页这种要建多张 SettingsExpander 的页面上会明显卡顿。
        NavFrame.Navigate(pageType, null, new SuppressNavigationTransitionInfo());

        // 界面上没有后退按钮，但 Frame 默认会把每次访问过的页面压入 BackStack
        // 强引用着。切页几次就积压几份页面实例（含整棵可视化树），
        // 主窗口隐藏时这些都无法回收，是常驻内存的一大来源。
        // 这里立刻清掉，只保留正在显示的页。
        NavFrame.BackStack.Clear();
        NavFrame.ForwardStack.Clear();
    }

    /// <summary>
    /// 释放当前页面可视化树（主窗口隐藏到托盘时调用）。
    ///
    /// 直接给 <see cref="NavFrame"/> 的 Content 置 null 不会触发导航流程，
    /// 因此页面的 <c>OnNavigatedFrom</c> 不会执行。必须显式通知实现了
    /// <see cref="Pages.IPageLifecycle"/> 的页面退订全局事件，否则它
    /// 在隐藏后仍会收到 DisplayBus / BrightnessHub / AutoScene 的刷新，
    /// 白耗 CPU，也会被这些强引用钉住而无法回收。
    ///
    /// 之后由隐藏在 1.2 秒后的 <c>CompactAndTrim</c> 做真正的阻塞式 GC。
    /// </summary>
    private void ReleasePageContent()
    {
        try
        {
            if (NavFrame.Content is not null)
            {
                _lastPageType = NavFrame.Content.GetType();

                if (NavFrame.Content is Pages.IPageLifecycle lifecycle)
                {
                    try { lifecycle.DetachFromHost(); }
                    catch (Exception ex) { Log.Warn($"page detach failed: {ex.Message}"); }
                }
            }

            NavFrame.Content = null;
            NavFrame.BackStack.Clear();
            NavFrame.ForwardStack.Clear();
        }
        catch (Exception ex)
        {
            Log.Warn($"release page content failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 显示主窗口时恢复页面：已释放则按上次的页面类型重建，否则不动。
    /// 与 <see cref="LoadInitialPage"/> 分工：前者幂等只管首次首页，
    /// 这里专门处理「收起后重新呼出」的页面恢复。
    /// </summary>
    private void EnsureInitialPageLoaded()
    {
        if (NavFrame.Content is not null) return;
        _lastPageType ??= typeof(OverviewPage);
        Navigate(_lastPageType);
    }

    /// <summary>
    /// 静默启动（启动即最小化到托盘、从不显示主窗口）时释放页面树，把驻留内存降下来。
    ///
    /// 带竞态保护：若延迟期间用户已把主窗口显示出来（点了托盘，<c>Visible</c> 为真），
    /// 则不动，避免抽走正在渲染的页面；否则释放页面，用户稍后点开时走
    /// <see cref="EnsureInitialPageLoaded"/> 恢复。
    /// </summary>
    public void ReleasePageForTrayStart()
    {
        // 竞态保护：若延迟期间窗口已被显示（用户点了托盘打开主窗口），
        // 说明页面正在被渲染/使用，不能抽走；否则释放页面，之后点开时经
        // EnsureInitialPageLoaded 恢复。
        if (_everShown) return;
        if (NavFrame.Content is null) return;

        ReleasePageContent();
        _ = Task.Run(async () =>
        {
            await Task.Delay(1200).ConfigureAwait(false);
            MemoryTrimmer.CompactAndTrim("tray start");
        });
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_forceExit) return;

        // 没有托盘图标时「最小化到托盘」等于把窗口藏进无处可点的死角
        // (既关不掉、也没托盘可以唤回),必须按退出处理。
        if (App.Settings.CloseBehavior == "exit" || !App.Settings.ShowTrayIcon)
        {
            ExitFromTray();
            return;
        }

        args.Cancel = true;
        MinimizeToTray();
    }

    private void MinimizeToTray()
    {
        if (App.Settings.ShowTrayIcon)
        {
            _appWindow?.Hide();
        }

        // 窗口隐藏后界面不再渲染，是回收工作集的最佳时机。
        //
        // 这里刻意走立即回收（force + 先压缩托管堆），不排队也不看内存压力：
        // 主窗口隐藏意味着用户已经把它收进托盘、较长一段时间不会再看，
        // 那批交换链、字形位图、着色器缓存确实用不上了。
        // CompactAndTrim 会先 GC.Collect 把托管堆压紧、再把工作集换出，
        // 任务管理器的数字才能真掉到十几 MB。
        // 与迷你面板不同——面板收起往往只是临时瞄一眼，几秒后又要打开，
        // 立刻交还反而让下次展开重新缺页。
        //
        // 稍等一拍再修剪：Hide() 之后 XAML 还要跑完收起动画、释放交换链，
        // 立刻清工作集会和那批释放操作抢同一批页。
        MemoryTrimmer.EndActivity(ActivitySources.MainWindow);

        // 隐藏时释放页面可视化树：退订全局事件、置空 Content，让渲染原生资源
        // 与积压在 BackStack 里的历史页都能离开；随后的 CompactAndTrim 再压实。
        ReleasePageContent();

        _ = Task.Run(async () =>
        {
            await Task.Delay(1200).ConfigureAwait(false);
            MemoryTrimmer.CompactAndTrim("window hidden");
        });
    }

    /// <summary>
    /// 从托盘退出程序。
    ///
    /// 顺序很重要：先清理资源，再真正结束进程。
    /// 之前这里只调了 App.Shutdown()——那只是我们自己的资源清理方法，
    /// 不会结束进程，结果就是托盘图标没了、窗口也没了，
    /// 但进程还在后台跑，用户既看不到也关不掉。
    /// </summary>
    private void ExitFromTray()
    {
        _forceExit = true;

        try
        {
            PowerSuspensionState.Resumed -= OnSystemResumed;
            ThemeSwitcher.Settled -= OnThemeSettled;
            _themeTrimHooked = false;

            _tray.Dispose();
            _tray.Show(false);

            MemoryTrimmer.SetKeepWarm(false);
            _flyout?.CloseFlyout();
            _flyout = null;

            App.Current.Shutdown();

            _appWindow?.Destroy();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "exit cleanup failed");
        }
        finally
        {
            // 无论清理过程中哪一步出错,都必须确保后台显示器进程被回收并真正结束进程,
            // 否则会出现「托盘没了、窗口关了,但进程树还在后台跑」。
            try { App.Displays?.Dispose(); } catch { }

            // 用 Environment.Exit 而不是 Application.Exit:
            // 后者要等 UI 线程把消息队列排空,而 DDC 相关的后台线程
            // 可能还有未完成的写入,会导致进程迟迟不退。
            Environment.Exit(0);
        }
    }

    private void Dispatch(Action action)
    {
        if (DispatcherQueue is null || DispatcherQueue.HasThreadAccess)
        {
            action();
            return;
        }

        DispatcherQueue.TryEnqueue(() => action());
    }

    private void HookThemeChange()
    {
        if (Content is not FrameworkElement root) return;

        root.ActualThemeChanged += (_, _) =>
        {
            ApplyCaptionButtonTheme(root.ActualTheme);
            ApplyBrandIcon(root.ActualTheme);
            _tray.ApplyTheme(root.ActualTheme);
            _tray.UpdateState(TrayState.Ready, root.ActualTheme == ElementTheme.Dark ? "深色" : "浅色");

            // 纯色背景是"取一次 Brush 就固化"的写法，主题变了要重新取。
            // 注意只换画刷，不能重建 SystemBackdrop——旧 backdrop 还挂在窗口上，
            // 反复创建会直接崩在 Microsoft.UI.Xaml.dll（0xc0000005）。
            ApplySolidBackground(App.Settings.BackdropStyle);
        };
    }

    private void ApplyCaptionButtonTheme(ElementTheme theme)
    {
        if (_appWindow is null) return;

        try
        {
            bool dark = theme == ElementTheme.Dark;
            var titleBar = _appWindow.TitleBar;

            Color foreground = dark ? Colors.White : Color.FromArgb(255, 0, 0, 0);
            titleBar.ButtonForegroundColor = foreground;
            titleBar.ButtonHoverForegroundColor = foreground;
            titleBar.ButtonPressedForegroundColor = foreground;
            titleBar.ForegroundColor = foreground;

            titleBar.ButtonBackgroundColor = Colors.Transparent;
            titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
            titleBar.ButtonHoverBackgroundColor = dark
                ? Color.FromArgb(24, 255, 255, 255)
                : Color.FromArgb(24, 0, 0, 0);
            titleBar.ButtonPressedBackgroundColor = dark
                ? Color.FromArgb(36, 255, 255, 255)
                : Color.FromArgb(36, 0, 0, 0);
            titleBar.ButtonInactiveForegroundColor = dark
                ? Color.FromArgb(0x66, 255, 255, 255)
                : Color.FromArgb(0x66, 0, 0, 0);

            ForceCaptionRedraw();
        }
        catch (Exception ex)
        {
            Log.Warn($"apply caption button theme failed: {ex.Message}");
        }
    }

    private void ForceCaptionRedraw()
    {
        if (_hwnd == IntPtr.Zero) return;

        _ = RedrawWindow(_hwnd, IntPtr.Zero, IntPtr.Zero, RdwInvalidate | RdwFrame | RdwUpdateNow);
    }

    private const uint RdwInvalidate = 0x0001;
    private const uint RdwFrame = 0x0400;
    private const uint RdwUpdateNow = 0x0100;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool RedrawWindow(IntPtr hwnd, IntPtr updateRect, IntPtr updateRgn, uint flags);
}
