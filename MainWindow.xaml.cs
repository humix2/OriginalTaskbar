using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using OriginalTaskbar.Fan;
using WindowsDesktop;

namespace OriginalTaskbar;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly PerformanceCounter _cpuCounter = new("Processor", "% Processor Time", "_Total");

    private readonly Dictionary<string, (PerformanceCounter Recv, PerformanceCounter Sent)> _netCounters = new();
    private DateTime _lastNetRefresh = DateTime.MinValue;

    private readonly LowLevelKeyboardHook _keyboardHook = new();
    private readonly DispatcherTimer _reHideTaskbarTimer = new() { Interval = TimeSpan.FromSeconds(1.5) };
    private bool _winKeyIsDown;
    private bool _otherKeyPressedDuringWin;
    private readonly TaskbarWatcher _taskbarWatcher = new();

    // Belt-and-suspenders: whatever shows the taskbar back (a virtual-desktop-switch animation,
    // an Explorer-restart, a Windows 11 transition window we've never seen before, ...), this
    // guarantees it gets hidden again within one interval, without needing to reverse-engineer
    // exactly how Explorer did it this time.
    //
    // TaskbarWatcher already re-hides the taskbar the instant Explorer shows it, so this is only
    // a fallback; it used to run every 150 ms and re-enumerate every process and window each
    // time, which alone kept a core ~10% busy and prevented deep CPU idle on battery.
    private readonly DispatcherTimer _taskbarEnforceTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    // Fullscreen changes arrive via ABN_FULLSCREENAPP and foreground-window events; this slow
    // poll only catches a window that goes fullscreen in place without either firing.
    private readonly DispatcherTimer _fullscreenCheckTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _hiddenForFullscreen;

    private readonly RunningAppsService _runningApps = new();
    private readonly WindowEventWatcher _windowEvents = new();
    // Bursts of window events (an app opening fires dozens) collapse into one refresh.
    private readonly DispatcherTimer _appsDebounceTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    // Safety net in case some change produced no event we listen for.
    private readonly DispatcherTimer _appsRefreshTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    private bool _isRefreshingApps;
    private bool _appsRefreshPending;
    private HashSet<IntPtr> _shownAppHandles = new();

    private readonly TrayIconMirrorService _trayIconMirror = new();
    // UI Automation across into Explorer is one of the most expensive things this app does.
    private readonly DispatcherTimer _trayIconRefreshTimer = new() { Interval = TimeSpan.FromSeconds(5) };

    // Everything periodic is suspended while nobody can see the bar (screen off, session locked,
    // fullscreen app in front).
    private bool _displayOn = true;
    private bool _sessionLocked;
    private IntPtr _displayStateNotification;
    private int _tickCount;

    private readonly AppBarService _appBar = new();
    private readonly DispatcherTimer _pinRetryTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private int _pinAttempts;

    private readonly AppSettings _settings = AppSettings.Load();
    private bool _batteryPresent;

    private FanStatus? _fanStatus;
    private bool _isRefreshingFan;
    private int _fanMisses;

    public MainWindow()
    {
        InitializeComponent();
        LogStartupDiagnostics();
        ApplyVisibility();
        UpdateBattery();
        ShowFanStatus(null);
        _ = RefreshFanAsync();

        Left = 0;
        Top = 0;
        Width = SystemParameters.PrimaryScreenWidth;

        // First sample of a PerformanceCounter is always 0; warm it up before the timer starts.
        _cpuCounter.NextValue();
        RefreshNetworkCounters();

        _timer.Tick += Timer_Tick;
        _timer.Start();

        // EnumWindows + per-window virtual-desktop/icon lookups are too slow to run on the UI
        // thread every tick (was stalling the clock and, worse, making the window unresponsive
        // enough that Task Manager's "End Task" escalated straight to a hard kill, skipping our
        // taskbar-restore cleanup). Runs on its own slower timer, off the UI thread.
        _appsRefreshTimer.Tick += async (_, _) => await RefreshRunningAppsAsync();
        _appsRefreshTimer.Start();
        _appsDebounceTimer.Tick += async (_, _) =>
        {
            _appsDebounceTimer.Stop();
            await RefreshRunningAppsAsync();
        };
        _windowEvents.WindowChanged += OnWindowChanged;

        _trayIconRefreshTimer.Tick += (_, _) => RefreshTrayIcons();
        _trayIconRefreshTimer.Start();

        SystemEvents.SessionSwitch += OnSessionSwitch;

        TaskbarService.HideAll();
        _reHideTaskbarTimer.Tick += (_, _) =>
        {
            _reHideTaskbarTimer.Stop();
            TaskbarService.HideAll();
        };
        _keyboardHook.KeyDown += OnGlobalKeyDown;
        _keyboardHook.KeyUp += OnGlobalKeyUp;
        _taskbarWatcher.SuppressRehide = () => _reHideTaskbarTimer.IsEnabled;

        _fullscreenCheckTimer.Tick += (_, _) => UpdateFullscreenSuppression();
        _fullscreenCheckTimer.Start();
        // Re-check with our own detector rather than trusting the flag: ABN_FULLSCREENAPP is
        // per-monitor and we only care about the primary one.
        _appBar.FullscreenAppChanged += _ => UpdateFullscreenSuppression();

        _taskbarEnforceTimer.Tick += (_, _) =>
        {
            if (!_reHideTaskbarTimer.IsEnabled) TaskbarService.EnsureHidden();
        };
        _taskbarEnforceTimer.Start();

        _pinRetryTimer.Tick += (_, _) => TryPinToAllDesktops();

        SourceInitialized += (_, _) =>
        {
            // ShowInTaskbar="False" alone keeps us off the taskbar button strip, but Alt+Tab
            // uses a separate rule (WS_EX_TOOLWINDOW, no WS_EX_APPWINDOW) - without it, this
            // always-running bar shows up as an entry that does nothing useful to switch to.
            HideFromAltTab();

            // The library's first call spins up an internal message-only window that requires
            // an STA thread. Force that init to happen here, on the UI thread, before the apps
            // list refresh (which runs on a background ThreadPool/MTA thread) can ever trigger
            // it there and crash.
            WarmUpVirtualDesktopApi();
            TryPinToAllDesktops();
            TryRegisterAppBar();
            UpdateDesktopLabel();

            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            System.Windows.Interop.HwndSource.FromHwnd(hwnd)?.AddHook(PowerWndProc);
            var displayGuid = NativeMethods.GUID_CONSOLE_DISPLAY_STATE;
            _displayStateNotification = NativeMethods.RegisterPowerSettingNotification(
                hwnd, ref displayGuid, NativeMethods.DEVICE_NOTIFY_WINDOW_HANDLE);
        };
        VirtualDesktop.CurrentChanged += OnVirtualDesktopChanged;
    }

    private void RefreshTrayIcons()
    {
        try
        {
            var fresh = _trayIconMirror.GetNotifyIcons();

            // Re-assigning ItemsSource rebuilds every item container and re-renders the bar;
            // when nothing visible changed, just hand the existing items the fresh UIA elements.
            if (TrayIconList.ItemsSource is List<TrayIconInfo> current &&
                current.Count == fresh.Count &&
                current.Zip(fresh).All(p => p.First.Name == p.Second.Name && ReferenceEquals(p.First.Icon, p.Second.Icon)))
            {
                for (var i = 0; i < current.Count; i++) current[i].Element = fresh[i].Element;
                return;
            }

            TrayIconList.ItemsSource = fresh;
        }
        catch (Exception ex)
        {
            Log.Write($"Failed to refresh tray icons: {ex.Message}");
        }
    }

    private void TrayIcon_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: TrayIconInfo info }) return;
        TrayIconMirrorService.Invoke(info.Element);
    }

    private static void LogStartupDiagnostics()
    {
        var isElevated = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
        Log.Write("OS build: " + Environment.OSVersion.Version);
        Log.Write("Running elevated (admin): " + isElevated);
        Log.Write("VirtualDesktop.IsSupported: " + VirtualDesktop.IsSupported);
        if (isElevated)
        {
            Log.Write("WARNING: running elevated while Explorer normally is not - " +
                      "virtual-desktop COM calls to the shell commonly fail across this privilege boundary.");
        }
    }

    private void WarmUpVirtualDesktopApi()
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            VirtualDesktop.IsCurrentVirtualDesktop(hwnd);
            Log.Write("VirtualDesktop API warm-up succeeded.");
        }
        catch (Exception ex)
        {
            Log.Write($"VirtualDesktop API warm-up failed:\n{ex}");
        }
    }

    private void TryPinToAllDesktops()
    {
        // The virtual-desktop pin API is undocumented and version-sensitive; a failure here
        // (elevation mismatch, unsupported Windows build, etc.) must never take the bar down.
        //
        // Right after the window is created, Explorer often hasn't indexed it as an
        // "ApplicationView" yet, so the very first pin attempt commonly fails with
        // TYPE_E_ELEMENTNOTFOUND. Retry a few times with a short delay instead of giving up.
        try
        {
            var pinned = this.Pin();
            if (pinned)
            {
                Log.Write($"Pin to all desktops: OK (attempt {_pinAttempts + 1})");
                _pinRetryTimer.Stop();
                return;
            }
            Log.Write($"Pin to all desktops: returned false (attempt {_pinAttempts + 1})");
        }
        catch (Exception ex)
        {
            Log.Write($"Pin attempt {_pinAttempts + 1} failed:\n{ex.Message}");
        }

        _pinAttempts++;
        if (_pinAttempts >= 10)
        {
            Log.Write("Giving up pinning to all desktops after 10 attempts.");
            _pinRetryTimer.Stop();
            return;
        }

        if (!_pinRetryTimer.IsEnabled) _pinRetryTimer.Start();
    }

    private void HideFromAltTab()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        var exStyle = (long)NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE);
        exStyle = (exStyle | NativeMethods.WS_EX_TOOLWINDOW) & ~NativeMethods.WS_EX_APPWINDOW;
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, (IntPtr)exStyle);
    }

    private void TryRegisterAppBar()
    {
        try
        {
            _appBar.Register(this, Height);
            Log.Write("AppBar registered.");
        }
        catch (Exception ex)
        {
            Log.Write($"Failed to register AppBar:\n{ex}");
        }
    }

    private void UpdateFullscreenSuppression()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        var isFullscreen = FullscreenDetector.IsForegroundWindowFullscreen(hwnd);
        if (isFullscreen == _hiddenForFullscreen) return;

        _hiddenForFullscreen = isFullscreen;
        Visibility = isFullscreen ? Visibility.Hidden : Visibility.Visible;
        UpdateActivity();
    }

    private void OnWindowChanged(uint eventType, IntPtr hwnd)
    {
        if (eventType == WindowEventWatcher.EVENT_SYSTEM_FOREGROUND)
        {
            UpdateFullscreenSuppression();
            // Focus changes alone don't alter the apps list (it's kept in first-seen order).
            return;
        }

        // A destroyed window only matters if it was one we're showing.
        if (eventType == WindowEventWatcher.EVENT_OBJECT_DESTROY && !_shownAppHandles.Contains(hwnd)) return;

        ScheduleAppsRefresh();
    }

    private void ScheduleAppsRefresh()
    {
        if (!IsBarSeen) { _appsRefreshPending = true; return; }
        _appsDebounceTimer.Stop();
        _appsDebounceTimer.Start();
    }

    private bool IsBarSeen => _displayOn && !_sessionLocked && !_hiddenForFullscreen;

    // Starts/stops the periodic work according to whether the bar can currently be seen.
    private void UpdateActivity()
    {
        var active = IsBarSeen;
        if (active && !_timer.IsEnabled)
        {
            Log.Write("Resuming periodic updates.");
            _timer.Start();
            _trayIconRefreshTimer.Start();
            _appsRefreshTimer.Start();
            Timer_Tick(null, EventArgs.Empty);
            UpdateDesktopLabel();
            RefreshTrayIcons();
            if (_appsRefreshPending)
            {
                _appsRefreshPending = false;
                _ = RefreshRunningAppsAsync();
            }
        }
        else if (!active && _timer.IsEnabled)
        {
            Log.Write("Suspending periodic updates.");
            _timer.Stop();
            _trayIconRefreshTimer.Stop();
            _appsRefreshTimer.Stop();
            _appsDebounceTimer.Stop();
        }

        // While the screen is off or the session is locked there's nothing to enforce or detect.
        var awake = _displayOn && !_sessionLocked;
        if (awake)
        {
            if (!_taskbarEnforceTimer.IsEnabled)
            {
                if (!_reHideTaskbarTimer.IsEnabled) TaskbarService.HideAll();
                _taskbarEnforceTimer.Start();
                _fullscreenCheckTimer.Start();
            }
        }
        else
        {
            _taskbarEnforceTimer.Stop();
            _fullscreenCheckTimer.Stop();
        }
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (e.Reason == SessionSwitchReason.SessionLock) _sessionLocked = true;
            else if (e.Reason == SessionSwitchReason.SessionUnlock) _sessionLocked = false;
            else return;
            UpdateActivity();
        });
    }

    private IntPtr PowerWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != NativeMethods.WM_POWERBROADCAST) return IntPtr.Zero;

        switch (wParam.ToInt32())
        {
            case NativeMethods.PBT_POWERSETTINGCHANGE:
                var setting = Marshal.PtrToStructure<NativeMethods.POWERBROADCAST_SETTING>(lParam);
                if (setting.PowerSetting == NativeMethods.GUID_CONSOLE_DISPLAY_STATE)
                {
                    _displayOn = setting.Data != 0; // dimmed still counts as on
                    UpdateActivity();
                }
                break;
            case NativeMethods.PBT_APMPOWERSTATUSCHANGE:
                // AC plugged/unplugged - reflect it now instead of at the next battery poll.
                UpdateBattery();
                break;
        }
        return IntPtr.Zero;
    }

    private void OnVirtualDesktopChanged(object? sender, VirtualDesktopChangedEventArgs e)
    {
        // Raised from the VirtualDesktop library's own internal listener thread, not our UI
        // thread - touching the Window (even just its handle) from here throws. Hop to the
        // Dispatcher first.
        Dispatcher.BeginInvoke(() =>
        {
            // Explorer's own virtual-desktop-switch animation re-shows the taskbar on its own;
            // react immediately here rather than waiting for _taskbarEnforceTimer's next tick.
            if (!_reHideTaskbarTimer.IsEnabled) TaskbarService.HideAll();

            UpdateDesktopLabel();
            _ = RefreshRunningAppsAsync();
        });
    }

    private async Task RefreshRunningAppsAsync()
    {
        if (!_settings.ShowRunningApps) return;
        if (_isRefreshingApps)
        {
            // Changes that arrive mid-refresh would otherwise be dropped until the fallback tick.
            _appsRefreshPending = true;
            return;
        }
        _isRefreshingApps = true;
        _appsRefreshPending = false;

        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            var apps = await Task.Run(() => _runningApps.GetCurrentDesktopApps(hwnd));
            Log.Write($"Running apps found: {apps.Count}");
            _shownAppHandles = apps.Select(a => a.Handle).ToHashSet();

            // Skip the rebuild/re-render when the list is effectively unchanged (the common case
            // for title-change events from browsers, players, etc. on windows we don't show).
            if (RunningAppsList.ItemsSource is List<AppWindowInfo> current &&
                current.Count == apps.Count &&
                current.Zip(apps).All(p => p.First.Handle == p.Second.Handle &&
                                           p.First.Title == p.Second.Title &&
                                           ReferenceEquals(p.First.Icon, p.Second.Icon)))
            {
                return;
            }

            RunningAppsList.ItemsSource = apps;
        }
        catch (Exception ex)
        {
            Log.Write($"Failed to refresh running apps list:\n{ex}");
        }
        finally
        {
            _isRefreshingApps = false;
            if (_appsRefreshPending && IsBarSeen)
            {
                _appsRefreshPending = false;
                ScheduleAppsRefresh();
            }
        }
    }

    private void RunningApp_Click(object sender, RoutedEventArgs e)
    {
        var hwnd = (IntPtr)((FrameworkElement)sender).Tag;
        if (NativeMethods.IsIconic(hwnd)) NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);
        NativeMethods.SetForegroundWindow(hwnd);
    }

    private void OnGlobalKeyDown(int vkCode)
    {
        if (vkCode == NativeMethods.VK_LWIN || vkCode == NativeMethods.VK_RWIN)
        {
            _winKeyIsDown = true;
            _otherKeyPressedDuringWin = false;
            return;
        }

        // Any other key going down while Win is held marks this as a combo (Win+1, Win+D, a
        // virtual-desktop-switch hotkey, ...) rather than a bare tap of the Windows key - those
        // don't need our taskbar revealed, and revealing it was exactly what made every Win+1
        // desktop switch flash the taskbar for the full grace period.
        if (_winKeyIsDown) _otherKeyPressedDuringWin = true;
    }

    private void OnGlobalKeyUp(int vkCode)
    {
        if (vkCode != NativeMethods.VK_LWIN && vkCode != NativeMethods.VK_RWIN) return;

        _winKeyIsDown = false;
        if (_otherKeyPressedDuringWin) return;

        // The Windows key was tapped alone: reveal the taskbar so Start menu behaves normally,
        // then hide it again after a short grace period.
        TaskbarService.ShowAll();
        _reHideTaskbarTimer.Stop();
        _reHideTaskbarTimer.Start();
    }

    private void ExitMenuItem_Click(object sender, RoutedEventArgs e) => Close();

    private void ToggleVisibility_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string key }) return;

        switch (key)
        {
            case "Clock": _settings.ShowClock = !_settings.ShowClock; break;
            case "ClockSeconds": _settings.ShowClockSeconds = !_settings.ShowClockSeconds; break;
            case "Cpu": _settings.ShowCpu = !_settings.ShowCpu; break;
            case "Memory": _settings.ShowMemory = !_settings.ShowMemory; break;
            case "Fan": _settings.ShowFan = !_settings.ShowFan; break;
            case "Network": _settings.ShowNetwork = !_settings.ShowNetwork; break;
            case "Battery": _settings.ShowBattery = !_settings.ShowBattery; break;
            case "DesktopLabel": _settings.ShowDesktopLabel = !_settings.ShowDesktopLabel; break;
            case "RunningApps": _settings.ShowRunningApps = !_settings.ShowRunningApps; break;
        }

        _settings.Save();
        ApplyVisibility();
        UpdateBattery();
    }

    private void ApplyVisibility()
    {
        ClockLabel.Visibility = ToVisibility(_settings.ShowClock);
        CpuSeparator.Visibility = ToVisibility(_settings.ShowCpu);
        CpuGroup.Visibility = ToVisibility(_settings.ShowCpu);
        MemorySeparator.Visibility = ToVisibility(_settings.ShowMemory);
        MemoryGroup.Visibility = ToVisibility(_settings.ShowMemory);
        FanGroup.Visibility = ToVisibility(_settings.ShowFan);
        NetworkSeparator.Visibility = ToVisibility(_settings.ShowNetwork);
        NetworkLabel.Visibility = ToVisibility(_settings.ShowNetwork);
        DesktopLabel.Visibility = ToVisibility(_settings.ShowDesktopLabel);
        RunningAppsList.Visibility = ToVisibility(_settings.ShowRunningApps);

        ShowClockMenuItem.IsChecked = _settings.ShowClock;
        ShowClockSecondsMenuItem.IsChecked = _settings.ShowClockSeconds;
        ShowCpuMenuItem.IsChecked = _settings.ShowCpu;
        ShowMemoryMenuItem.IsChecked = _settings.ShowMemory;
        ShowFanMenuItem.IsChecked = _settings.ShowFan;
        ShowNetworkMenuItem.IsChecked = _settings.ShowNetwork;
        ShowBatteryMenuItem.IsChecked = _settings.ShowBattery;
        ShowDesktopLabelMenuItem.IsChecked = _settings.ShowDesktopLabel;
        ShowRunningAppsMenuItem.IsChecked = _settings.ShowRunningApps;

        UpdateSeparators();
    }

    // Each separator sits in front of its item, so it's only shown when the item is visible
    // and something visible comes before it - otherwise a stray "|" would lead the group.
    private void UpdateSeparators()
    {
        var anyBefore = false;
        foreach (var (item, separator) in new (UIElement, UIElement)[]
                 {
                     (BatteryGroup, BatterySeparator),
                     (CpuGroup, CpuSeparator),
                     (MemoryGroup, MemorySeparator),
                     (FanGroup, FanSeparator),
                     (NetworkLabel, NetworkSeparator),
                 })
        {
            var visible = item.Visibility == Visibility.Visible;
            separator.Visibility = ToVisibility(visible && anyBefore);
            anyBefore |= visible;
        }

        ClockSeparator.Visibility = ToVisibility(
            ClockLabel.Visibility == Visibility.Visible && DesktopLabel.Visibility == Visibility.Visible);
    }

    private static Visibility ToVisibility(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    private void UpdateBattery()
    {
        if (!NativeMethods.GetSystemPowerStatus(out var status))
        {
            _batteryPresent = false;
            BatteryGroup.Visibility = Visibility.Collapsed;
            UpdateSeparators();
            return;
        }

        _batteryPresent = status.BatteryFlag != NativeMethods.BATTERY_FLAG_NO_SYSTEM_BATTERY &&
                          status.BatteryLifePercent != NativeMethods.BATTERY_PERCENTAGE_UNKNOWN;

        var visible = _batteryPresent && _settings.ShowBattery;
        BatteryGroup.Visibility = ToVisibility(visible);
        UpdateSeparators();
        if (!visible) return;

        var isCharging = status.ACLineStatus == NativeMethods.AC_LINE_ONLINE;
        BatteryIcon.Text = isCharging ? "🔌" : "🔋";
        BatteryLabel.Text = $"{status.BatteryLifePercent}%";
    }

    private void Timer_Tick(object? sender, EventArgs e)
    {
        ClockLabel.Text = DateTime.Now.ToString(_settings.ShowClockSeconds ? "HH:mm:ss" : "HH:mm");
        CpuLabel.Text = $"{_cpuCounter.NextValue():F0}%";

        var (_, _, usedPercent) = GetMemoryInfo();
        MemoryLabel.Text = $"{usedPercent:F0}%";

        var (recvPerSec, sentPerSec) = GetNetworkThroughput();
        NetworkLabel.Text = $"↓{FormatSpeed(recvPerSec)}    ↑{FormatSpeed(sentPerSec)}";

        // The desktop label is driven by VirtualDesktop.CurrentChanged; battery percentage moves
        // slowly and AC changes arrive via WM_POWERBROADCAST. Both only need an occasional
        // safety-net refresh (the desktop one is a cross-process COM call into Explorer).
        _tickCount++;
        // Ask less often while there is no service to answer.
        if (_settings.ShowFan && _tickCount % (_fanStatus is null ? 10 : 2) == 0) _ = RefreshFanAsync();
        if (_tickCount % 10 == 0)
        {
            UpdateDesktopLabel();
            UpdateBattery();
        }
    }

    private async Task RefreshFanAsync()
    {
        if (_isRefreshingFan) return;
        _isRefreshingFan = true;
        try
        {
            var status = await FanClient.GetStatusAsync();
            // The service serves one client at a time; don't blank the label over one missed turn.
            if (status is null && ++_fanMisses < 3 && _fanStatus is not null) return;
            ShowFanStatus(status);
        }
        catch (Exception ex)
        {
            Log.Write($"Failed to refresh fan status: {ex.Message}");
        }
        finally
        {
            _isRefreshingFan = false;
        }
    }

    private void ShowFanStatus(FanStatus? status)
    {
        if (status is not null) _fanMisses = 0;
        _fanStatus = status;

        // The speed jumps around too much to sit in the bar; it is in the tooltip instead.
        FanLabel.Text = status is null ? "—" : FanModeName(status.Mode) + (status.TempC is { } temp ? $" {temp:F0}℃" : "");
        FanIcon.Text = status?.State is FanState.Emergency or FanState.Error ? "⚠" : "🌀";
        FanGroup.ToolTip = status is null
            ? "ファン制御サービスが動いていません"
            : $"ファン：{FanModeName(status.Mode)}" + (status.Rpm is { } rpm ? $"（{rpm}rpm）" : "") + status.State switch
            {
                FanState.Emergency => "\n高温のため、本体の自動制御に戻しています",
                FanState.Yielded => "\n他のファン制御ソフトが動いているため、手を引いています",
                FanState.Error => "\n温度かファンを正しく読めないため、本体の自動制御に戻しています",
                _ => "",
            };

        FanModeMenu.IsEnabled = status is not null;
        foreach (MenuItem item in FanModeMenu.Items)
            item.IsChecked = status is not null && (string)item.Tag == status.Mode.ToString();
    }

    private static string FanModeName(FanMode mode) => mode switch
    {
        FanMode.Quiet => "静か",
        FanMode.Standard => "標準",
        FanMode.Max => "最大",
        _ => "自動",
    };

    private async void FanMode_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is not MenuItem { Tag: string tag }) return;
            ShowFanStatus(await FanClient.SetModeAsync(Enum.Parse<FanMode>(tag)));
        }
        catch (Exception ex)
        {
            Log.Write($"Failed to set fan mode: {ex.Message}");
        }
    }

    private void UpdateDesktopLabel()
    {
        try
        {
            var desktops = VirtualDesktop.GetDesktops();
            var current = VirtualDesktop.Current;
            var index = Array.FindIndex(desktops, d => d.Id == current.Id);
            DesktopLabel.Text = index >= 0 ? $"Desktop{index + 1}" : string.Empty;
        }
        catch (Exception ex)
        {
            Log.Write($"Failed to update desktop label: {ex.Message}");
        }
    }

    private static (double UsedGb, double TotalGb, double UsedPercent) GetMemoryInfo()
    {
        var status = new MEMORYSTATUSEX();
        GlobalMemoryStatusEx(status);

        const double bytesPerGb = 1024d * 1024 * 1024;
        double totalGb = status.ullTotalPhys / bytesPerGb;
        double freeGb = status.ullAvailPhys / bytesPerGb;
        double usedGb = totalGb - freeGb;

        return (usedGb, totalGb, status.dwMemoryLoad);
    }

    private (double RecvBytesPerSec, double SentBytesPerSec) GetNetworkThroughput()
    {
        if (DateTime.Now - _lastNetRefresh > TimeSpan.FromSeconds(30))
        {
            RefreshNetworkCounters();
        }

        double recv = 0, sent = 0;
        foreach (var (recvCounter, sentCounter) in _netCounters.Values)
        {
            recv += recvCounter.NextValue();
            sent += sentCounter.NextValue();
        }

        return (recv, sent);
    }

    private void RefreshNetworkCounters()
    {
        _lastNetRefresh = DateTime.Now;

        var category = new PerformanceCounterCategory("Network Interface");
        var currentInstances = category.GetInstanceNames();

        foreach (var stale in _netCounters.Keys.Except(currentInstances).ToList())
        {
            _netCounters[stale].Recv.Dispose();
            _netCounters[stale].Sent.Dispose();
            _netCounters.Remove(stale);
        }

        foreach (var instance in currentInstances)
        {
            if (_netCounters.ContainsKey(instance)) continue;

            var recvCounter = new PerformanceCounter("Network Interface", "Bytes Received/sec", instance);
            var sentCounter = new PerformanceCounter("Network Interface", "Bytes Sent/sec", instance);
            recvCounter.NextValue();
            sentCounter.NextValue();
            _netCounters[instance] = (recvCounter, sentCounter);
        }
    }

    private static string FormatSpeed(double bytesPerSec)
    {
        double kbPerSec = bytesPerSec / 1024;
        return kbPerSec >= 1024
            ? $"{kbPerSec / 1024:F1}MB/s"
            : $"{kbPerSec:F0}KB/s";
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        _appsRefreshTimer.Stop();
        _trayIconRefreshTimer.Stop();
        _pinRetryTimer.Stop();
        _reHideTaskbarTimer.Stop();
        _fullscreenCheckTimer.Stop();
        _taskbarEnforceTimer.Stop();
        _appsDebounceTimer.Stop();
        _keyboardHook.Dispose();
        _taskbarWatcher.Dispose();
        _windowEvents.Dispose();
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        if (_displayStateNotification != IntPtr.Zero)
            NativeMethods.UnregisterPowerSettingNotification(_displayStateNotification);
        VirtualDesktop.CurrentChanged -= OnVirtualDesktopChanged;
        _appBar.Unregister();
        TaskbarService.ShowAll();

        _cpuCounter.Dispose();
        foreach (var (recv, sent) in _netCounters.Values)
        {
            recv.Dispose();
            sent.Dispose();
        }
        base.OnClosed(e);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private class MEMORYSTATUSEX
    {
        public uint dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }
}
