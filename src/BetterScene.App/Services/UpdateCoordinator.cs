using BetterScene.Core;

namespace BetterScene.App.Services;

public enum UpdateStage
{
    Idle,
    Checking,
    Available,
    Downloading,
    ReadyToInstall,
    Installing,
    Error,
}

public readonly record struct UpdateState(
    UpdateStage Stage,
    UpdateInfo Info,
    double Progress,
    string ErrorMessage,
    string LastCheckedUtc)
{
    public static UpdateState Initial(string lastCheckedUtc) =>
        new(UpdateStage.Idle, UpdateInfo.None, 0, string.Empty, lastCheckedUtc);
}

/// <summary>
/// 更新检查与下载的统一状态机（与 Momomi / MechCtrl 对齐）：
/// - 自动更新开启时仅在后台静默下载校验并停在 <see cref="UpdateStage.ReadyToInstall"/>，
///   不强行打断用户当前操作；点击胶囊/面板提示/设置页按钮后立即重启完成安装。
/// - 手动检查/手动更新统一走这里，确保顶栏胶囊、迷你面板与设置页状态完全同步。
/// </summary>
public sealed class UpdateCoordinator : IDisposable
{
    private readonly object _gate = new();
    private Timer? _timer;
    private bool _busy;
    private bool _disposed;
    private string? _preparedScript;
    private string? _preparedVersion;
    private UpdateState _state = UpdateState.Initial(string.Empty);

    public UpdateState State
    {
        get
        {
            lock (_gate) return _state;
        }
    }

    /// <summary>任意状态变化时在 UI 线程触发。</summary>
    public event Action<UpdateState>? StateChanged;

    /// <summary>发现新版本（尚未下载）时触发（UI 线程）。第二个参数表示是否弹系统通知。</summary>
    public event Action<UpdateInfo, bool>? UpdateAvailable;

    /// <summary>后台静默下载完成、已就绪等待重启时触发（UI 线程）。第二个参数表示是否弹系统通知。</summary>
    public event Action<UpdateInfo, bool>? UpdateReadyToInstall;

    /// <summary>手动检查无更新时触发（UI 线程）。</summary>
    public event Action? UpToDate;

    /// <summary>手动检查失败时触发（UI 线程）。</summary>
    public event Action<string>? CheckFailed;

    public void Start()
    {
        if (_disposed) return;

        SetState(UpdateState.Initial(App.Settings.UpdateLastCheckedUtc));
        ScheduleNextTick();

        if (!App.Settings.AutoCheckUpdate || !App.Settings.UpdateCheckOnStartup) return;

        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(12)).ConfigureAwait(false);
            if (_disposed) return;

            bool ok = await CheckAsync(manual: false).ConfigureAwait(false);
            if (!ok && !_disposed)
            {
                // 开机网络/Wi-Fi 可能尚未就绪，60 秒后静默重试一次。
                await Task.Delay(TimeSpan.FromSeconds(60)).ConfigureAwait(false);
                if (!_disposed) await CheckAsync(manual: false).ConfigureAwait(false);
            }
        });
    }

    public void Refresh()
    {
        if (_disposed) return;
        ScheduleNextTick();
    }

    /// <summary>执行一次更新检查。返回网络检查是否成功。</summary>
    public async Task<bool> CheckAsync(bool manual)
    {
        if (_disposed) return false;

        lock (_gate)
        {
            if (_busy) return true;
            _busy = true;
        }

        UpdateState prev = State;
        if (manual)
        {
            SetState(prev with { Stage = UpdateStage.Checking, ErrorMessage = string.Empty });
        }

        try
        {
            AppSettings settings = App.Settings;
            if (!manual && !settings.AutoCheckUpdate) return true;

            (UpdateInfo info, bool checkOk) = await UpdateService
                .TryCheckAsync(settings.GitHubAccelerator)
                .ConfigureAwait(false);

            if (!checkOk)
            {
                Log.Warn("update check failed (network/mirrors), keeping last check time");
                if (manual)
                {
                    SetState(prev with { Stage = UpdateStage.Error, ErrorMessage = "检查更新失败，请检查网络或加速源" });
                    Post(() => CheckFailed?.Invoke("检查更新失败，请检查网络或加速源"));
                }
                return false;
            }

            MarkChecked();
            string checkedUtc = App.Settings.UpdateLastCheckedUtc;

            if (!info.HasUpdate)
            {
                SetState(new UpdateState(UpdateStage.Idle, UpdateInfo.None, 0, string.Empty, checkedUtc));
                if (manual) Post(() => UpToDate?.Invoke());
                return true;
            }

            if (!manual &&
                string.Equals(settings.UpdateSkippedVersion, info.LatestVersion, StringComparison.Ordinal))
            {
                Log.Info($"update v{info.LatestVersion} skipped by user");
                SetState(new UpdateState(UpdateStage.Idle, UpdateInfo.None, 0, string.Empty, checkedUtc));
                return true;
            }

            // 如果该版本已经提前下载好，直接保持 ReadyToInstall。
            if (HasPreparedFor(info.LatestVersion))
            {
                SetState(new UpdateState(UpdateStage.ReadyToInstall, info, 1.0, string.Empty, checkedUtc));
                return true;
            }

            SetState(new UpdateState(UpdateStage.Available, info, 0, string.Empty, checkedUtc));

            if (settings.UpdateAutoInstall)
            {
                // 后台静默下载准备，完成后停在 ReadyToInstall 等待用户点击重启。
                await DownloadInternalAsync(info, autoRestart: false, notifyOnReady: !settings.UpdateSuppressNotifications)
                    .ConfigureAwait(false);
                return true;
            }

            bool notify = manual || !settings.UpdateSuppressNotifications;
            Post(() => UpdateAvailable?.Invoke(info, notify));
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"update check failed: {ex.Message}");
            if (manual)
            {
                SetState(prev with { Stage = UpdateStage.Error, ErrorMessage = ex.Message });
                Post(() => CheckFailed?.Invoke(ex.Message));
            }
            return false;
        }
        finally
        {
            lock (_gate) _busy = false;
        }
    }

    /// <summary>用户主动点击「立即更新」或「重启以更新」。</summary>
    public async Task<bool> StartManualUpdateAsync()
    {
        if (_disposed) return false;

        UpdateState current = State;
        if (current.Stage == UpdateStage.ReadyToInstall && HasPreparedFor(current.Info.LatestVersion))
        {
            return RestartToInstall();
        }

        if (!current.Info.HasUpdate) return false;

        lock (_gate)
        {
            if (_busy) return false;
            _busy = true;
        }

        try
        {
            return await DownloadInternalAsync(current.Info, autoRestart: true, notifyOnReady: false)
                .ConfigureAwait(false);
        }
        finally
        {
            lock (_gate) _busy = false;
        }
    }

    /// <summary>若更新包已下载就绪，立即拉起静默更新脚本并退出本进程。</summary>
    public bool RestartToInstall()
    {
        string? script;
        UpdateState current;
        lock (_gate)
        {
            script = _preparedScript;
            current = _state;
        }

        if (string.IsNullOrWhiteSpace(script) || !File.Exists(script)) return false;

        SetState(current with { Stage = UpdateStage.Installing });
        return UpdateService.LaunchPreparedAndExit(script);
    }

    private async Task<bool> DownloadInternalAsync(UpdateInfo info, bool autoRestart, bool notifyOnReady)
    {
        string checkedUtc = App.Settings.UpdateLastCheckedUtc;
        SetState(new UpdateState(UpdateStage.Downloading, info, 0, string.Empty, checkedUtc));

        double lastReported = -1;
        var progress = new Progress<double>(p =>
        {
            double clamped = Math.Clamp(p, 0, 1);
            if (Math.Abs(clamped - lastReported) < 0.01 && clamped < 1.0) return;
            lastReported = clamped;
            SetState(new UpdateState(UpdateStage.Downloading, info, clamped, string.Empty, checkedUtc));
        });

        string? script = await UpdateService
            .PrepareAsync(info, App.Settings.GitHubAccelerator, progress)
            .ConfigureAwait(false);

        if (script is null)
        {
            SetState(new UpdateState(UpdateStage.Available, info, 0, "下载或校验失败，可重试", checkedUtc));
            if (!autoRestart)
            {
                bool notify = !App.Settings.UpdateSuppressNotifications;
                Post(() => UpdateAvailable?.Invoke(info, notify));
            }
            return false;
        }

        lock (_gate)
        {
            _preparedScript = script;
            _preparedVersion = info.LatestVersion;
        }

        if (autoRestart)
        {
            SetState(new UpdateState(UpdateStage.Installing, info, 1.0, string.Empty, checkedUtc));
            return UpdateService.LaunchPreparedAndExit(script);
        }

        SetState(new UpdateState(UpdateStage.ReadyToInstall, info, 1.0, string.Empty, checkedUtc));
        Post(() => UpdateReadyToInstall?.Invoke(info, notifyOnReady));
        return true;
    }

    private bool HasPreparedFor(string version)
    {
        lock (_gate)
        {
            return !string.IsNullOrWhiteSpace(_preparedScript)
                && string.Equals(_preparedVersion, version, StringComparison.Ordinal)
                && File.Exists(_preparedScript);
        }
    }

    public void SkipVersion(string version)
    {
        App.Settings.UpdateSkippedVersion = version;
        SettingsStore.SaveDeferred(App.Settings);
        SetState(new UpdateState(UpdateStage.Idle, UpdateInfo.None, 0, string.Empty, App.Settings.UpdateLastCheckedUtc));
    }

    public void ClearSkip()
    {
        App.Settings.UpdateSkippedVersion = string.Empty;
        SettingsStore.SaveDeferred(App.Settings);
        SetState(State);
    }

    private void SetState(UpdateState next)
    {
        lock (_gate) _state = next;
        Post(() => StateChanged?.Invoke(next));
    }

    private static void Post(Action action)
    {
        var queue = App.Ui;
        if (queue is null) return;
        if (queue.HasThreadAccess) action();
        else queue.TryEnqueue(() => action());
    }

    private void ScheduleNextTick()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;

            int hours = App.Settings.UpdateCheckIntervalHours;
            if (hours <= 0 || _disposed) return;

            _timer = new Timer(_ => OnTick(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        }
    }

    private void OnTick()
    {
        if (_disposed) return;

        try
        {
            if (!App.Settings.AutoCheckUpdate) return;

            int hours = App.Settings.UpdateCheckIntervalHours;
            if (hours <= 0) return;

            if (!IsDue(hours)) return;

            _ = CheckAsync(manual: false);
        }
        catch (Exception ex)
        {
            Log.Warn($"update tick failed: {ex.Message}");
        }
    }

    private static bool IsDue(int hours)
    {
        string raw = App.Settings.UpdateLastCheckedUtc;
        if (string.IsNullOrWhiteSpace(raw)) return true;

        if (!DateTime.TryParse(raw, null,
            System.Globalization.DateTimeStyles.RoundtripKind, out DateTime last))
        {
            return true;
        }

        TimeSpan elapsed = DateTime.UtcNow - last.ToUniversalTime();
        if (elapsed < TimeSpan.Zero) return true;

        return elapsed >= TimeSpan.FromHours(hours);
    }

    private static void MarkChecked()
    {
        App.Settings.UpdateLastCheckedUtc = DateTime.UtcNow.ToString("O");
        SettingsStore.SaveDeferred(App.Settings);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }
    }
}
