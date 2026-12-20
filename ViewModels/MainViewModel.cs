using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using Lumina.Models;
using Lumina.Services;

namespace Lumina.ViewModels
{
    public class MainViewModel : INotifyPropertyChanged
    {
        private readonly ThemeService _themeService;
        private readonly MonitorService _monitorService;
        private readonly NightLightService _nightLightService;
        private readonly SettingsService _settingsService;
        private readonly ScheduleService _scheduleService;
        private readonly LogitechKeys _keyboard;

        private AppSettings _settings;
        private int _disposed;
        private bool _isUpdatingMasterBrightness = false;
        private bool _isUpdatingIndividualBrightness = false;

        public ObservableCollection<MonitorInfo> Monitors { get; } = new();

        public MainViewModel(
            ThemeService themeService,
            MonitorService monitorService,
            NightLightService nightLightService,
            SettingsService settingsService,
            ScheduleService scheduleService)
        {
            _themeService = themeService;
            _monitorService = monitorService;
            _nightLightService = nightLightService;
            _settingsService = settingsService;
            _scheduleService = scheduleService;

            _settings = _settingsService.Load();

            _themeService.ThemeChanged += OnThemeChanged;
            _nightLightService.StateChanged += OnNightLightStateChanged;
            _scheduleService.ScheduleTriggered += OnScheduleTriggered;
            _scheduleService.SetActiveMonitorsProvider(() => Monitors);
            _monitorService.InternalBrightnessChanged += OnInternalBrightnessChanged;
            _monitorService.StartWmiBrightnessWatcher();

            try
            {
                Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
                Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
                Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;
                _isWorkstationLocked = NativeMethods.IsWorkstationLocked();
                App.Log($"[MainViewModel] Initial lock state: locked={_isWorkstationLocked}");

                // Safeguard: Check if VIDEOCONLOCK or VIDEOIDLE was left at <= 5s due to an unexpected termination
                if (NativeMethods.PowerGetActiveScheme(IntPtr.Zero, out IntPtr pGuid) == 0 && pGuid != IntPtr.Zero)
                {
                    Guid scheme = (Guid)Marshal.PtrToStructure(pGuid, typeof(Guid))!;
                    NativeMethods.LocalFree(pGuid);
                    Guid subVideo = NativeMethods.GUID_SUB_VIDEO;
                    Guid videoConLock = NativeMethods.GUID_VIDEOCONLOCK;
                    Guid videoIdle = NativeMethods.GUID_VIDEOIDLE;
                    uint acVal = 60, dcVal = 60, idleAc = 300, idleDc = 180;
                    NativeMethods.PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref subVideo, ref videoConLock, out acVal);
                    NativeMethods.PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref subVideo, ref videoConLock, out dcVal);
                    NativeMethods.PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref subVideo, ref videoIdle, out idleAc);
                    NativeMethods.PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref subVideo, ref videoIdle, out idleDc);
                    if (acVal <= 5 || dcVal <= 5 || (idleAc > 0 && idleAc <= 5) || (idleDc > 0 && idleDc <= 5))
                    {
                        uint targetIdleAc = (idleAc > 0 && idleAc <= 5) ? 300u : idleAc;
                        uint targetIdleDc = (idleDc > 0 && idleDc <= 5) ? 180u : idleDc;
                        NativeMethods.RestoreConsoleLockDisplayTimeout(60, 60, targetIdleAc, targetIdleDc);
                        App.Log($"[Power] Startup recovered VIDEOCONLOCK/VIDEOIDLE from AC={acVal}s/DC={dcVal}s (Idle AC={idleAc}s/DC={idleDc}s) -> restored");
                    }
                }
            }
            catch (Exception ex)
            {
                App.Log($"[MainViewModel] Could not hook SystemEvents or check lock state: {ex.Message}");
            }

            // Scan HID devices while the UI thread enumerates displays. Key steps
            // are dispatched on that thread after the monitor list is populated.
            _keyboard = new LogitechKeys(System.Windows.Threading.Dispatcher.CurrentDispatcher, StepMasterBrightness);
            _keyboard.Enable(LogitechKeysEnabled);
            try
            {
                App.Log("MainViewModel: RefreshMonitors started");
                RefreshMonitors();
                App.Log("MainViewModel: RefreshMonitors completed");

                UpdateThemeProperties();

                App.Log("MainViewModel: RefreshNightLightInfo started");
                RefreshNightLightInfo();
                App.Log("MainViewModel: RefreshNightLightInfo completed");

                UpdateExecutionState();

                if (_settings.PreventSleep)
                {
                    System.Threading.Tasks.Task.Delay(2500).ContinueWith(_ =>
                    {
                        System.Windows.Application.Current?.Dispatcher.Invoke(() => ReapplyAwakeState());
                    });
                }
            }
            catch
            {
                _keyboard.Dispose();
                throw;
            }
        }

        private System.Threading.CancellationTokenSource? _displayChangeCts;
        private System.Threading.CancellationTokenSource? _lockPowerOffCts;
        private bool _displayChangedWhileLocked = false;
        private volatile int _consoleDisplayState = 1; // 0 = Off, 1 = On, 2 = Dimmed

        public void OnConsoleDisplayStateChanged(byte state)
        {
            _consoleDisplayState = state;
            if (state == 0)
            {
                // Displays have powered down! Cancel any remaining post-lock power-off waves
                // so we never disturb the sleeping display or USB-C DP Alt-Mode link.
                try
                {
                    _lockPowerOffCts?.Cancel();
                }
                catch { }

                // Restore normal VIDEOCONLOCK (60s) and VIDEOIDLE (300s/180s) 2 seconds after the display turns off.
                // This ensures that when the user later wakes the laptop (or reconnects USB-C) while still on the lock screen,
                // Windows keeps the video signal alive for the full 60+ seconds instead of cutting the DisplayPort/USB-C link
                // after 1 second mid-handshake.
                System.Threading.Tasks.Task.Run(async () =>
                {
                    try
                    {
                        await System.Threading.Tasks.Task.Delay(2000);
                        RestoreLockDisplayTimeout();
                    }
                    catch { }
                });
            }
            else if (state == 1)
            {
                // If Windows turned the display on and the workstation is actually unlocked (e.g. after ARSO boot),
                // ensure _isWorkstationLocked is synced.
                if (_isWorkstationLocked && !NativeMethods.IsWorkstationLocked())
                {
                    _isWorkstationLocked = false;
                    App.Log("[Power] Workstation detected unlocked on display wake -> syncing state");
                    RestoreLockDisplayTimeout();
                    if (_displayChangedWhileLocked)
                    {
                        _displayChangedWhileLocked = false;
                        ScheduleDisplaySettingsRefresh(isDisplayEvent: true);
                    }
                }
            }
        }

        private void OnDisplaySettingsChanged(object? sender, EventArgs e)
        {
            App.Log("[MainViewModel] SystemEvents.DisplaySettingsChanged triggered");
            ScheduleDisplaySettingsRefresh(isDisplayEvent: true);
        }

        private void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
        {
            App.Log($"[MainViewModel] SystemEvents.PowerModeChanged triggered: Mode={e.Mode}");
            if (_settings.PreventSleep)
            {
                ReapplyAwakeState();
            }
        }

        private void OnSessionSwitch(object? sender, Microsoft.Win32.SessionSwitchEventArgs e)
        {
            App.Log($"[MainViewModel] SystemEvents.SessionSwitch triggered: Reason={e.Reason}");
            if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionLock)
            {
                _isWorkstationLocked = true;
                try
                {
                    _displayChangeCts?.Cancel();
                    _displayChangeCts?.Dispose();
                    _displayChangeCts = null;
                }
                catch { }
                App.Log("[Power] Workstation locked");
            }
            else if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionUnlock)
            {
                _isWorkstationLocked = false;
                try
                {
                    _lockPowerOffCts?.Cancel();
                    _lockPowerOffCts?.Dispose();
                    _lockPowerOffCts = null;
                }
                catch { }
                App.Log("[Power] Workstation unlocked: restoring displays and awake state");
                RestoreLockDisplayTimeout();

                // Always schedule a progressive display refresh on unlock so external USB-C / DP monitors
                // have their physical DDC/CI handles cleanly re-acquired after link training settles.
                _displayChangedWhileLocked = false;
                ScheduleDisplaySettingsRefresh(isDisplayEvent: true);
            }

            if (_settings.PreventSleep)
            {
                ReapplyAwakeState();
            }
        }

        public void ScheduleDisplaySettingsRefresh(bool isDisplayEvent = true)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (_isWorkstationLocked)
            {
                if (!NativeMethods.IsWorkstationLocked())
                {
                    _isWorkstationLocked = false;
                    App.Log("[Power] Workstation detected unlocked during display refresh -> syncing state");
                    RestoreLockDisplayTimeout();
                }
                else
                {
                    if (isDisplayEvent)
                    {
                        _displayChangedWhileLocked = true;
                        App.Log("[MainViewModel] Display change event deferred because workstation is locked");
                    }
                    return;
                }
            }

            try
            {
                _displayChangeCts?.Cancel();
                _displayChangeCts?.Dispose();
            }
            catch { }

            _displayChangeCts = new System.Threading.CancellationTokenSource();
            var token = _displayChangeCts.Token;

            System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    // Stage 1: Wait 2.0s after the display change event.
                    // This gives the USB-C DP Alt mode / HDMI / GPU link training time to settle.
                    await System.Threading.Tasks.Task.Delay(2000, token);
                    if (token.IsCancellationRequested || _isWorkstationLocked) return;

                    int prevActiveCount = 0;
                    await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                    {
                        prevActiveCount = Monitors.Count(m => m.IsActive);
                    });

                    if (isDisplayEvent)
                    {
                        App.Log("[MainViewModel] Display change detection (Stage 1 @ 2.0s) -> scanning monitors in background");
                    }
                    var detected1 = _monitorService.EnumerateMonitors();
                    if (token.IsCancellationRequested || _isWorkstationLocked) return;

                    int newActiveCount = detected1.Count(m => m.IsActive);
                    await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                    {
                        ApplyDetectedMonitors(detected1);
                    });

                    // If triggered by a generic WM_DEVICECHANGE (DBT_DEVNODES_CHANGED) and the active monitor count
                    // did not change in Stage 1, skip Stages 2 and 3 to avoid redundant I2C/WMI polling.
                    if (!isDisplayEvent && newActiveCount == prevActiveCount)
                    {
                        return;
                    }

                    // Stage 2: Wait another 2.0s (4.0s total from event).
                    // Slower USB-C docks or 4K/high-res monitors often need 2.5-3.5s to finish DDC/CI initialization.
                    await System.Threading.Tasks.Task.Delay(2000, token);
                    if (token.IsCancellationRequested || _isWorkstationLocked) return;

                    App.Log("[MainViewModel] Display change detection (Stage 2 @ 4.0s) -> scanning monitors in background");
                    var detected2 = _monitorService.EnumerateMonitors();
                    if (token.IsCancellationRequested || _isWorkstationLocked) return;

                    await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                    {
                        ApplyDetectedMonitors(detected2);
                    });

                    // Stage 3: If only 1 monitor was detected so far (e.g. laptop internal screen),
                    // wait another 2.0s (6.0s total) for exceptionally slow docks/monitors.
                    int count = 0;
                    await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                    {
                        count = Monitors.Count;
                    });

                    if (count <= 1)
                    {
                        await System.Threading.Tasks.Task.Delay(2000, token);
                        if (token.IsCancellationRequested || _isWorkstationLocked) return;

                        App.Log("[MainViewModel] Display change detection (Stage 3 @ 6.0s, count <= 1) -> scanning monitors in background");
                        var detected3 = _monitorService.EnumerateMonitors();
                        if (token.IsCancellationRequested || _isWorkstationLocked) return;

                        await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                        {
                            ApplyDetectedMonitors(detected3);
                        });
                    }
                }
                catch (System.OperationCanceledException)
                {
                    // Debounced by a newer event or cancelled on lock
                }
                catch (Exception ex)
                {
                    App.Log($"[MainViewModel] Error during scheduled monitor refresh: {ex.Message}");
                }
            }, token);
        }

        public AppSettings Settings => _settings;

        #region Theme Properties

        public bool IsLightTheme => _themeService.IsLightTheme();
        public bool IsDarkMode => !IsLightTheme;
        public bool IsSystemLightTheme => _themeService.IsSystemLightTheme();

        // In Dark mode -> show Sun icon (to switch to Light mode). In Light mode -> show Moon icon (to switch to Dark mode).
        public Wpf.Ui.Controls.SymbolRegular ThemeToggleSymbol => IsLightTheme ? Wpf.Ui.Controls.SymbolRegular.WeatherMoon24 : Wpf.Ui.Controls.SymbolRegular.WeatherSunny24;
        public string ThemeToggleToolTip => IsLightTheme ? "Switch to Dark Mode" : "Switch to Light Mode";

        public string ThemeStatusText => IsLightTheme ? "Light Mode Active" : "Dark Mode Active";
        public string ThemeSubText => IsLightTheme
            ? "Windows shell and supported applications are using bright theme."
            : "Windows shell and supported applications are using dark theme.";

        public void ToggleTheme()
        {
            bool newIsLight = !IsLightTheme;
            SetTheme(newIsLight);
        }

        public void SetDarkMode()
        {
            if (IsLightTheme)
            {
                SetTheme(false);
            }
        }

        public void SetLightMode()
        {
            if (!IsLightTheme)
            {
                SetTheme(true);
            }
        }

        public void SetTheme(bool isLight)
        {
            _themeService.SetTheme(isLight);
            if (_settings.LinkBrightnessToTheme && Monitors.Count > 0)
            {
                uint targetBrightness = isLight ? _settings.DayBrightness : _settings.NightBrightness;
                MasterBrightness = targetBrightness;
            }

            UpdateThemeProperties();
        }

        private void OnThemeChanged(bool isLight)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            System.Windows.Application.Current.Dispatcher.Invoke(() =>
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                if (_settings.LinkBrightnessToTheme && Monitors.Count > 0)
                {
                    uint targetBrightness = isLight ? _settings.DayBrightness : _settings.NightBrightness;
                    MasterBrightness = targetBrightness;
                }
                UpdateThemeProperties();
            });
        }

        private void OnNightLightStateChanged(bool isActive)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                RefreshNightLightInfo();
            });
        }

        private void OnScheduleTriggered(bool isDay)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            System.Windows.Application.Current.Dispatcher.Invoke(() =>
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                UpdateThemeProperties();
                OnPropertyChanged(nameof(NextToggleStatusText));
                if (_settings.AutoBrightnessEnabled)
                {
                    uint target = isDay ? _settings.DayBrightness : _settings.NightBrightness;
                    MasterBrightness = target;
                }
            });
        }

        private void UpdateThemeProperties()
        {
            OnPropertyChanged(nameof(IsLightTheme));
            OnPropertyChanged(nameof(IsDarkMode));
            OnPropertyChanged(nameof(IsSystemLightTheme));
            OnPropertyChanged(nameof(ThemeToggleSymbol));
            OnPropertyChanged(nameof(ThemeToggleToolTip));
            OnPropertyChanged(nameof(ThemeStatusText));
            OnPropertyChanged(nameof(ThemeSubText));
        }

        #endregion

        #region Monitor Properties

        private uint _masterBrightness = 50;
        public uint MasterBrightness
        {
            get => _masterBrightness;
            set
            {
                if (_masterBrightness == value) return;
                _pendingKeyTarget = null;
                ApplyMasterBrightness(value);
            }
        }

        private void ApplyMasterBrightness(uint value)
        {
            _masterBrightness = Math.Clamp(value, 0, 100);
            OnPropertyChanged(nameof(MasterBrightness));
            OnPropertyChanged(nameof(MasterBrightnessText));
            if (_isUpdatingIndividualBrightness) return;

            _isUpdatingMasterBrightness = true;
            try
            {
                foreach (var mon in Monitors)
                {
                    if (mon.IsActive) _monitorService.SetBrightness(mon, _masterBrightness);
                }
            }
            finally { _isUpdatingMasterBrightness = false; }
        }

        public string MasterBrightnessText => $"{MasterBrightness}%";

        public string ConnectedMonitorsCountText
        {
            get
            {
                int activeCount = Monitors.Count(m => m.IsActive);
                int totalCount = Monitors.Count;
                if (totalCount == 0) return "No compatible displays detected";
                if (activeCount == totalCount)
                {
                    return totalCount == 1 ? "1 display connected" : $"{totalCount} displays connected";
                }
                return $"{activeCount} Active Display{(activeCount == 1 ? "" : "s")} ({totalCount} total)";
            }
        }

        private MonitorInfo? FindExistingMonitor(IEnumerable<MonitorInfo> list, MonitorInfo fresh)
        {
            // 1. Exact ID match
            var match = list.FirstOrDefault(m => m.Id == fresh.Id);
            if (match != null) return match;

            // 2. Match by PnP Device ID
            if (!string.IsNullOrEmpty(fresh.PnpDeviceId))
            {
                match = list.FirstOrDefault(m => !string.IsNullOrEmpty(m.PnpDeviceId) &&
                    string.Equals(m.PnpDeviceId, fresh.PnpDeviceId, StringComparison.OrdinalIgnoreCase));
                if (match != null) return match;
            }

            // 3. For DDC/CI external monitors, match by FriendlyName or legacy ID format (e.g. DDC_DISPLAY2_xxx vs DDC_DISPLAY1_xxx)
            if (fresh.Type == MonitorType.DdcCi)
            {
                match = list.FirstOrDefault(m => m.Type == MonitorType.DdcCi &&
                    string.Equals(m.FriendlyName, fresh.FriendlyName, StringComparison.OrdinalIgnoreCase));
                if (match != null) return match;

                match = list.FirstOrDefault(m => m.Type == MonitorType.DdcCi &&
                    (m.Id.StartsWith("DDC_DISPLAY") || fresh.Id.StartsWith("DDC_DISPLAY")) &&
                    m.Id.EndsWith($"_{fresh.DeviceName}"));
                if (match != null) return match;
            }

            return null;
        }

        private void MigrateMonitorSettings(string oldId, string newId)
        {
            if (string.IsNullOrEmpty(oldId) || string.IsNullOrEmpty(newId) || oldId == newId) return;

            bool changed = false;
            if (_settings.CustomMonitorNames.TryGetValue(oldId, out var customName))
            {
                _settings.CustomMonitorNames[newId] = customName;
                _settings.CustomMonitorNames.Remove(oldId);
                changed = true;
            }

            if (_settings.CustomInputNames.TryGetValue(oldId, out var inputNames))
            {
                _settings.CustomInputNames[newId] = inputNames;
                _settings.CustomInputNames.Remove(oldId);
                changed = true;
            }

            if (_settings.VisibleInputCodes.TryGetValue(oldId, out var visCodes))
            {
                _settings.VisibleInputCodes[newId] = visCodes;
                _settings.VisibleInputCodes.Remove(oldId);
                changed = true;
            }

            if (_settings.KnownExternalMonitorIds.Remove(oldId))
            {
                _settings.KnownExternalMonitorIds.Add(newId);
                changed = true;
            }

            if (changed)
            {
                SaveSettings();
            }
        }

        public void RefreshMonitors(bool forceRecreate = false)
        {
            var detected = _monitorService.EnumerateMonitors();
            ApplyDetectedMonitors(detected, forceRecreate);
        }

        private bool _refreshingForKeys;
        private uint? _pendingKeyTarget;

        internal async Task PrepareBrightnessKeysAsync()
        {
            if (!LogitechKeysEnabled || _refreshingForKeys || Volatile.Read(ref _disposed) != 0) return;
            if (_settings.KnownExternalMonitorIds.Count == 0 ||
                Monitors.Any(m => m.Type == MonitorType.DdcCi && m.IsActive)) return;
            if (_isWorkstationLocked || _consoleDisplayState == 0)
            {
                _displayChangedWhileLocked = true;
                return;
            }

            _refreshingForKeys = true;
            try
            {
                foreach (int delay in new[] { 1500, 3000 })
                {
                    await Task.Delay(delay);
                    if (Volatile.Read(ref _disposed) != 0 || !LogitechKeysEnabled ||
                        _isWorkstationLocked || _consoleDisplayState == 0) return;
                    if (Monitors.Any(m => m.Type == MonitorType.DdcCi && m.IsActive)) break;
                    App.Log("[Brightness] Retrying missing external display");
                    await RefreshMonitorsAsync(forceRecreate: true);
                }
                if (Volatile.Read(ref _disposed) != 0 || !LogitechKeysEnabled) return;
                if (_pendingKeyTarget is uint target)
                {
                    // The initial display list may have omitted a screen. Reapply
                    // the latest key target even when the displayed value matches.
                    ApplyMasterBrightness(target);
                }
                App.Log($"[Brightness] Keyboard display refresh complete: {Monitors.Count(m => m.IsActive)} active");
            }
            catch (Exception ex)
            {
                App.Log($"[Brightness] Keyboard display refresh failed: {ex.Message}");
            }
            finally
            {
                _pendingKeyTarget = null;
                _refreshingForKeys = false;
            }
        }

        public async System.Threading.Tasks.Task RefreshMonitorsAsync(bool forceRecreate = false)
        {
            var detected = await System.Threading.Tasks.Task.Run(() => _monitorService.EnumerateMonitors());
            if (System.Windows.Application.Current?.Dispatcher != null)
            {
                await System.Windows.Application.Current.Dispatcher.InvokeAsync(() => ApplyDetectedMonitors(detected, forceRecreate));
            }
            else
            {
                ApplyDetectedMonitors(detected, forceRecreate);
            }
        }

        public void ApplyDetectedMonitors(List<MonitorInfo> detected, bool forceRecreate = false)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            bool sameActiveSet = !forceRecreate &&
                Monitors.Count > 0 &&
                Monitors.Count(m => m.IsActive) == detected.Count &&
                detected.All(d => FindExistingMonitor(Monitors.Where(m => m.IsActive), d) != null);

            if (sameActiveSet)
            {
                // In-place update without resetting UI elements or slider focus
                for (int i = 0; i < detected.Count; i++)
                {
                    var fresh = detected[i];
                    var existing = FindExistingMonitor(Monitors, fresh);
                    if (existing == null) continue;

                    if (existing.Id != fresh.Id)
                    {
                        MigrateMonitorSettings(existing.Id, fresh.Id);
                        existing.Id = fresh.Id;
                    }

                    existing.IsActive = true;
                    existing.HMonitor = fresh.HMonitor;
                    existing.PnpDeviceId = fresh.PnpDeviceId;
                    existing.PhysicalHandle = fresh.PhysicalHandle;
                    existing.MinBrightness = fresh.MinBrightness;
                    existing.MaxBrightness = fresh.MaxBrightness;
                    existing.SupportsAudioVolume = fresh.SupportsAudioVolume;
                    existing.SupportsAudioMute = fresh.SupportsAudioMute;
                    existing.SupportsInputSelect = fresh.SupportsInputSelect;
                    if (fresh.SupportsInputSelect && existing.AllInputOptions.Count == 0 && fresh.AllInputOptions.Count > 0)
                    {
                        foreach (var opt in fresh.AllInputOptions)
                        {
                            existing.AllInputOptions.Add(opt);
                        }
                        ConfigureMonitorInputOptions(existing);
                    }
                    if (!_isUpdatingIndividualBrightness && !_isUpdatingMasterBrightness)
                    {
                        SetObservedBrightness(existing, _monitorService.GetDetectedBrightness(fresh));
                    }
                    existing.CurrentVolume = fresh.CurrentVolume;
                    existing.IsMuted = fresh.IsMuted;
                    if (fresh.ActiveInputCode.HasValue && !existing.IsSwitchingInput)
                    {
                        existing.ActiveInputCode = fresh.ActiveInputCode;
                        existing.SelectedInputCode = fresh.SelectedInputCode;
                    }

                    foreach (var opt in existing.AllInputOptions)
                    {
                        opt.IsConnected = (fresh.ActiveInputCode.HasValue && opt.Code == fresh.ActiveInputCode.Value);
                    }
                }
                App.Log($"[MainViewModel] RefreshMonitors: {Monitors.Count} monitors updated in place");
                OnPropertyChanged(nameof(ConnectedMonitorsCountText));
                return;
            }

            var updatedMonitors = new List<MonitorInfo>();
            int monitorIndex = 1;

            // 1. Add or update detected active monitors
            foreach (var fresh in detected)
            {
                var existing = FindExistingMonitor(Monitors, fresh);
                var mon = existing ?? fresh;

                if (existing != null && existing.Id != fresh.Id)
                {
                    MigrateMonitorSettings(existing.Id, fresh.Id);
                    existing.Id = fresh.Id;
                }

                mon.IsActive = true;
                mon.HMonitor = fresh.HMonitor;
                mon.PnpDeviceId = fresh.PnpDeviceId;
                mon.PhysicalHandle = fresh.PhysicalHandle;
                mon.MinBrightness = fresh.MinBrightness;
                mon.MaxBrightness = fresh.MaxBrightness;
                mon.SupportsAudioVolume = fresh.SupportsAudioVolume;
                mon.SupportsAudioMute = fresh.SupportsAudioMute;
                mon.SupportsInputSelect = fresh.SupportsInputSelect;
                SetObservedBrightness(mon, _monitorService.GetDetectedBrightness(fresh));
                mon.CurrentVolume = fresh.CurrentVolume;
                mon.IsMuted = fresh.IsMuted;
                if (fresh.ActiveInputCode.HasValue && !mon.IsSwitchingInput)
                {
                    mon.ActiveInputCode = fresh.ActiveInputCode;
                    mon.SelectedInputCode = fresh.SelectedInputCode;
                }

                if (existing == null)
                {
                    SetupMonitorEventsAndSettings(mon, monitorIndex);
                }

                foreach (var opt in mon.AllInputOptions)
                {
                    opt.IsConnected = (fresh.ActiveInputCode.HasValue && opt.Code == fresh.ActiveInputCode.Value);
                }

                updatedMonitors.Add(mon);
                monitorIndex++;
            }

            // 2. Retain previously known external monitors that switched to another PC/input
            foreach (var prev in Monitors)
            {
                bool alreadyAdded = updatedMonitors.Any(u =>
                    u.Id == prev.Id ||
                    (!string.IsNullOrEmpty(u.PnpDeviceId) && !string.IsNullOrEmpty(prev.PnpDeviceId) && string.Equals(u.PnpDeviceId, prev.PnpDeviceId, StringComparison.OrdinalIgnoreCase)) ||
                    (u.Type == MonitorType.DdcCi && string.Equals(u.FriendlyName, prev.FriendlyName, StringComparison.OrdinalIgnoreCase)));

                if (!alreadyAdded && prev.Type == MonitorType.DdcCi)
                {
                    prev.IsActive = false;
                    foreach (var opt in prev.AllInputOptions)
                    {
                        opt.IsConnected = false;
                    }
                    updatedMonitors.Add(prev);
                }
            }

            Monitors.Clear();
            foreach (var m in updatedMonitors)
            {
                Monitors.Add(m);
            }

            if (Monitors.Count > 0)
            {
                var active = Monitors.Where(m => m.IsActive).ToList();
                _masterBrightness = active.Count > 0
                    ? (uint)Math.Round(active.Average(m => m.CurrentBrightness))
                    : 50;
                OnPropertyChanged(nameof(MasterBrightness));
                OnPropertyChanged(nameof(MasterBrightnessText));
            }

            OnPropertyChanged(nameof(ConnectedMonitorsCountText));
            App.Log($"[MainViewModel] RefreshMonitors completed. Total: {Monitors.Count} (Active: {Monitors.Count(m => m.IsActive)})");
        }

        private void SetupMonitorEventsAndSettings(MonitorInfo mon, int monitorIndex)
        {
            if (_settings.CustomMonitorNames.TryGetValue(mon.Id, out var savedCustomName) && !string.IsNullOrWhiteSpace(savedCustomName))
            {
                mon.CustomName = savedCustomName;
            }
            else
            {
                var legacyKey = _settings.CustomMonitorNames.Keys.FirstOrDefault(k =>
                    k.EndsWith($"_{monitorIndex}") ||
                    k.Contains(mon.FriendlyName, StringComparison.OrdinalIgnoreCase) ||
                    k.Contains(mon.DeviceName, StringComparison.OrdinalIgnoreCase));

                if (legacyKey != null && _settings.CustomMonitorNames.TryGetValue(legacyKey, out var legacyName) && !string.IsNullOrWhiteSpace(legacyName))
                {
                    mon.CustomName = legacyName;
                    _settings.CustomMonitorNames.Remove(legacyKey);
                    _settings.CustomMonitorNames[mon.Id] = legacyName;
                    SaveSettings();
                }
            }

            if (mon.Type == MonitorType.DdcCi && !_settings.KnownExternalMonitorIds.Contains(mon.Id))
            {
                _settings.KnownExternalMonitorIds.Add(mon.Id);
                SaveSettings();
            }

            ConfigureMonitorInputOptions(mon);

            mon.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(MonitorInfo.CustomName))
                {
                    if (string.IsNullOrWhiteSpace(mon.CustomName))
                    {
                        _settings.CustomMonitorNames.Remove(mon.Id);
                    }
                    else
                    {
                        _settings.CustomMonitorNames[mon.Id] = mon.CustomName.Trim();
                    }
                    SaveSettings();
                }
                else if (e.PropertyName == nameof(MonitorInfo.CurrentBrightness) &&
                         !_isUpdatingMasterBrightness && !_isUpdatingIndividualBrightness)
                {
                    _pendingKeyTarget = null;
                    _isUpdatingIndividualBrightness = true;
                    _monitorService.SetBrightness(mon, mon.CurrentBrightness);
                    var active = Monitors.Where(m => m.IsActive).ToList();
                    if (active.Count > 0)
                    {
                        _masterBrightness = (uint)Math.Round(active.Average(m => m.CurrentBrightness));
                        OnPropertyChanged(nameof(MasterBrightness));
                        OnPropertyChanged(nameof(MasterBrightnessText));
                    }
                    _isUpdatingIndividualBrightness = false;
                }
            };

            mon.OnVolumeChanged = (m, vol, muted) =>
            {
                _monitorService.SetVolume(m, vol, muted);
            };

            mon.OnInputSelectionRequested = (m, targetCode) =>
            {
                if (!targetCode.HasValue) return;

                if (m.ActiveInputCode.HasValue && targetCode.Value == m.ActiveInputCode.Value)
                {
                    m.CancelInputSwitch();
                    return;
                }

                uint previousCode = m.ActiveInputCode ?? 0;
                var opt = m.AllInputOptions.FirstOrDefault(o => o.Code == targetCode.Value)
                       ?? m.InputOptions.FirstOrDefault(o => o.Code == targetCode.Value);
                string targetName = opt?.Name ?? $"Input (0x{targetCode.Value:X2})";

                Action<MonitorInfo, uint> executeSwitch = (monitorToSwitch, code) =>
                {
                    bool success = _monitorService.SetInputSource(monitorToSwitch, code);
                    if (success)
                    {
                        monitorToSwitch.ActiveInputCode = code;
                        monitorToSwitch.SelectedInputCode = code;
                        foreach (var o in monitorToSwitch.AllInputOptions)
                        {
                            o.IsConnected = (o.Code == code);
                        }
                    }
                    else
                    {
                        App.Log($"[MainViewModel] SetInputSource failed on {monitorToSwitch.FriendlyName} for 0x{code:X2}. Reverting.");
                        if (previousCode > 0)
                        {
                            monitorToSwitch.ActiveInputCode = previousCode;
                            monitorToSwitch.SelectedInputCode = previousCode;
                            foreach (var o in monitorToSwitch.AllInputOptions)
                            {
                                o.IsConnected = (o.Code == previousCode);
                            }
                        }
                    }
                };

                int delay = MonitorInputSwitchDelaySeconds;
                if (delay <= 0)
                {
                    m.CancelInputSwitch();
                    executeSwitch(m, targetCode.Value);
                }
                else
                {
                    m.StartInputCountdown(targetCode.Value, targetName, delay, executeSwitch);
                }
            };
        }

        private void ConfigureMonitorInputOptions(MonitorInfo mon)
        {
            if (_settings.CustomInputNames.TryGetValue(mon.Id, out var savedInputNames))
            {
                foreach (var kvp in savedInputNames)
                {
                    var existingOpt = mon.AllInputOptions.FirstOrDefault(o => o.Code == kvp.Key);
                    if (existingOpt != null)
                    {
                        if (!string.IsNullOrWhiteSpace(kvp.Value))
                        {
                            existingOpt.CustomName = kvp.Value;
                        }
                    }
                    else
                    {
                        mon.AllInputOptions.Add(new MonitorInputOption
                        {
                            Code = kvp.Key,
                            DefaultName = MonitorService.GetPortNameForCode(kvp.Key),
                            CustomName = kvp.Value,
                            IsVisibleInFlyout = true
                        });
                    }
                }
            }

            if (_settings.VisibleInputCodes.TryGetValue(mon.Id, out var visibleCodes) && visibleCodes != null)
            {
                foreach (var opt in mon.AllInputOptions)
                {
                    opt.IsVisibleInFlyout = visibleCodes.Contains(opt.Code);
                }
            }

            foreach (var opt in mon.AllInputOptions)
            {
                opt.OnConfigChanged = () =>
                {
                    if (!_settings.CustomInputNames.TryGetValue(mon.Id, out var inputDict))
                    {
                        inputDict = new Dictionary<uint, string>();
                        _settings.CustomInputNames[mon.Id] = inputDict;
                    }

                    if (opt.HasCustomName)
                    {
                        inputDict[opt.Code] = opt.CustomName!.Trim();
                    }
                    else
                    {
                        inputDict.Remove(opt.Code);
                    }

                    _settings.VisibleInputCodes[mon.Id] = mon.AllInputOptions
                        .Where(o => o.IsVisibleInFlyout)
                        .Select(o => o.Code)
                        .ToList();

                    SaveSettings();
                    mon.UpdateVisibleInputOptions();
                };
            }

            mon.UpdateVisibleInputOptions();
        }

        public void AddCustomInput(MonitorInfo monitor, uint code, string name)
        {
            if (monitor == null || code == 0) return;
            string portName = !string.IsNullOrWhiteSpace(name) ? name.Trim() : MonitorService.GetPortNameForCode(code);
            monitor.AddCustomInputOption(code, portName, true);
            ConfigureMonitorInputOptions(monitor);
            SaveSettings();
        }

        public void RemoveInputOption(MonitorInfo monitor, MonitorInputOption input)
        {
            if (monitor == null || input == null || input.IsConnected) return;
            monitor.RemoveInputOption(input);
            if (_settings.CustomInputNames.TryGetValue(monitor.Id, out var dict))
            {
                dict.Remove(input.Code);
            }
            if (_settings.VisibleInputCodes.TryGetValue(monitor.Id, out var visList))
            {
                visList.Remove(input.Code);
            }
            SaveSettings();
            monitor.UpdateVisibleInputOptions();
        }

        public async Task RefreshCurrentInputsAsync()
        {
            var ddcMonitors = Monitors.Where(m => m.IsActive && m.SupportsInputSelect && m.Type == MonitorType.DdcCi).ToList();
            if (ddcMonitors.Count == 0) return;

            await Task.Run(() =>
            {
                foreach (var mon in ddcMonitors)
                {
                    if (mon.IsSwitchingInput) continue;
                    uint? current = _monitorService.GetCurrentInputSource(mon);
                    if (current.HasValue && current.Value > 0 && current.Value != mon.ActiveInputCode)
                    {
                        App.Current.Dispatcher.Invoke(() =>
                        {
                            if (!mon.IsSwitchingInput)
                            {
                                mon.ActiveInputCode = current.Value;
                                mon.SelectedInputCode = current.Value;
                                foreach (var opt in mon.AllInputOptions)
                                {
                                    opt.IsConnected = (opt.Code == current.Value);
                                }
                            }
                        });
                    }
                }
            });
        }

        public void ResetInputName(MonitorInfo monitor, MonitorInputOption input)
        {
            if (monitor == null || input == null) return;
            input.CustomName = null;
            if (_settings.CustomInputNames.TryGetValue(monitor.Id, out var dict))
            {
                dict.Remove(input.Code);
                SaveSettings();
            }
            monitor.UpdateVisibleInputOptions();
        }

        public bool HasActiveInputSwitch => Monitors.Any(m => m.IsSwitchingInput);

        public void CancelAllInputSwitches()
        {
            foreach (var mon in Monitors)
            {
                mon.CancelInputSwitch();
            }
        }

        public void SetIndividualBrightness(MonitorInfo monitor, uint brightness)
        {
            _monitorService.SetBrightness(monitor, brightness);
        }

        public void ResetMonitorName(MonitorInfo monitor)
        {
            monitor.CustomName = null;
            _settings.CustomMonitorNames.Remove(monitor.Id);
            SaveSettings();
        }

        #endregion

        #region Schedule & Settings Properties

        public bool AutoThemeEnabled
        {
            get => _settings.AutoThemeEnabled;
            set
            {
                if (_settings.AutoThemeEnabled != value)
                {
                    _settings.AutoThemeEnabled = value;
                    OnPropertyChanged();
                    SaveSettings();
                    _scheduleService.EvaluateSchedule(force: true);
                }
            }
        }

        public int DayHour
        {
            get => _settings.DayTime.Hours;
            set
            {
                if (_settings.DayTime.Hours != value)
                {
                    _settings.DayTime = new TimeSpan(Math.Clamp(value, 0, 23), _settings.DayTime.Minutes, 0);
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(DayTimeDisplay));
                    SaveSettings();
                    _scheduleService.ResetLastAppliedState();
                }
            }
        }

        public int DayMinute
        {
            get => _settings.DayTime.Minutes;
            set
            {
                if (_settings.DayTime.Minutes != value)
                {
                    _settings.DayTime = new TimeSpan(_settings.DayTime.Hours, Math.Clamp(value, 0, 59), 0);
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(DayTimeDisplay));
                    SaveSettings();
                    _scheduleService.ResetLastAppliedState();
                }
            }
        }

        public string DayTimeDisplay => $"{_settings.DayTime.Hours:D2}:{_settings.DayTime.Minutes:D2}";

        public int NightHour
        {
            get => _settings.NightTime.Hours;
            set
            {
                if (_settings.NightTime.Hours != value)
                {
                    _settings.NightTime = new TimeSpan(Math.Clamp(value, 0, 23), _settings.NightTime.Minutes, 0);
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(NightTimeDisplay));
                    SaveSettings();
                    _scheduleService.ResetLastAppliedState();
                }
            }
        }

        public int NightMinute
        {
            get => _settings.NightTime.Minutes;
            set
            {
                if (_settings.NightTime.Minutes != value)
                {
                    _settings.NightTime = new TimeSpan(_settings.NightTime.Hours, Math.Clamp(value, 0, 59), 0);
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(NightTimeDisplay));
                    SaveSettings();
                    _scheduleService.ResetLastAppliedState();
                }
            }
        }

        public string NightTimeDisplay => $"{_settings.NightTime.Hours:D2}:{_settings.NightTime.Minutes:D2}";

        public bool AutoBrightnessEnabled
        {
            get => _settings.AutoBrightnessEnabled;
            set
            {
                if (_settings.AutoBrightnessEnabled != value)
                {
                    _settings.AutoBrightnessEnabled = value;
                    OnPropertyChanged();
                    SaveSettings();
                    _scheduleService.EvaluateSchedule(force: true);
                }
            }
        }

        public uint DayBrightness
        {
            get => _settings.DayBrightness;
            set
            {
                if (_settings.DayBrightness != value)
                {
                    _settings.DayBrightness = Math.Clamp(value, 0, 100);
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public uint NightBrightness
        {
            get => _settings.NightBrightness;
            set
            {
                if (_settings.NightBrightness != value)
                {
                    _settings.NightBrightness = Math.Clamp(value, 0, 100);
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public bool LinkBrightnessToTheme
        {
            get => _settings.LinkBrightnessToTheme;
            set
            {
                if (_settings.LinkBrightnessToTheme != value)
                {
                    _settings.LinkBrightnessToTheme = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public bool StartWithWindows
        {
            get => _settings.StartWithWindows;
            set
            {
                if (_settings.StartWithWindows != value)
                {
                    _settings.StartWithWindows = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public bool StartMinimized
        {
            get => _settings.StartMinimized;
            set
            {
                if (_settings.StartMinimized != value)
                {
                    _settings.StartMinimized = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public bool MinimizeToTray
        {
            get => _settings.MinimizeToTray;
            set
            {
                if (_settings.MinimizeToTray != value)
                {
                    _settings.MinimizeToTray = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public void SaveSettings()
        {
            _settingsService.Save(_settings);
        }

        #endregion

        #region Windows Night Light Integration

        private NightLightScheduleInfo _nightLightInfo = new();

        public bool IsNightLightSupported => _nightLightService.IsSupported();

        public bool SyncWithNightLight
        {
            get => _settings.SyncWithNightLight;
            set
            {
                if (_settings.SyncWithNightLight != value)
                {
                    _settings.SyncWithNightLight = value;
                    OnPropertyChanged();
                    SaveSettings();
                    _scheduleService.ResetLastAppliedState();
                    _scheduleService.EvaluateSchedule(force: true);
                }
            }
        }

        public int NightLightSyncMode
        {
            get => _settings.NightLightSyncMode;
            set
            {
                if (_settings.NightLightSyncMode != value)
                {
                    _settings.NightLightSyncMode = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(IsSyncModeFollowState));
                    OnPropertyChanged(nameof(IsSyncModeFollowSunset));
                    SaveSettings();
                    _scheduleService.ResetLastAppliedState();
                    _scheduleService.EvaluateSchedule(force: true);
                }
            }
        }

        public bool IsSyncModeFollowState
        {
            get => NightLightSyncMode == 0;
            set { if (value) NightLightSyncMode = 0; }
        }

        public bool IsSyncModeFollowSunset
        {
            get => NightLightSyncMode == 1;
            set { if (value) NightLightSyncMode = 1; }
        }

        public string NightLightStatusText
        {
            get
            {
                if (!IsNightLightSupported) return "Windows Night Light: Not available";
                bool active = _nightLightService.IsNightLightActive();
                return active ? "Night Light is currently ON" : "Night Light is currently OFF";
            }
        }

        public bool HasSolarTimes => _nightLightInfo.Sunset.HasValue && _nightLightInfo.Sunrise.HasValue;

        public string SunsetText => _nightLightInfo.Sunset.HasValue
            ? $"{_nightLightInfo.Sunset.Value.Hours:D2}:{_nightLightInfo.Sunset.Value.Minutes:D2}"
            : "—";

        public string SunriseText => _nightLightInfo.Sunrise.HasValue
            ? $"{_nightLightInfo.Sunrise.Value.Hours:D2}:{_nightLightInfo.Sunrise.Value.Minutes:D2}"
            : "—";

        public void RefreshNightLightInfo()
        {
            _nightLightInfo = _nightLightService.GetNightLightInfo();
            OnPropertyChanged(nameof(IsNightLightSupported));
            OnPropertyChanged(nameof(NightLightStatusText));
            OnPropertyChanged(nameof(SunsetText));
            OnPropertyChanged(nameof(SunriseText));
            OnPropertyChanged(nameof(HasSolarTimes));
            OnPropertyChanged(nameof(NextToggleStatusText));
        }

        public void ImportSunsetSunriseTimes()
        {
            RefreshNightLightInfo();
            if (_nightLightInfo.Sunset.HasValue && _nightLightInfo.Sunrise.HasValue)
            {
                DayHour = _nightLightInfo.Sunrise.Value.Hours;
                DayMinute = _nightLightInfo.Sunrise.Value.Minutes;
                NightHour = _nightLightInfo.Sunset.Value.Hours;
                NightMinute = _nightLightInfo.Sunset.Value.Minutes;
            }
        }

        #endregion

        #region Flyout & Automation Status Properties

        public bool IsMonitorsLinked
        {
            get => _settings.IsMonitorsLinked;
            set
            {
                if (_settings.IsMonitorsLinked != value)
                {
                    _settings.IsMonitorsLinked = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(LinkMonitorsButtonText));
                    OnPropertyChanged(nameof(LinkMonitorsIcon));
                    SaveSettings();
                }
            }
        }

        public string LinkMonitorsButtonText => IsMonitorsLinked ? "Linked" : "Independent";
        public string LinkMonitorsIcon => IsMonitorsLinked ? "\uE71B" : "\uE785"; // Link / Unlink icon

        public void ToggleMonitorsLinked()
        {
            IsMonitorsLinked = !IsMonitorsLinked;
        }

        public record LockDelayOption(string DisplayName, int Seconds);

        public static IReadOnlyList<LockDelayOption> LockDelayOptions { get; } = new List<LockDelayOption>
        {
            new("Instant (No delay)", 0),
            new("1 second", 1),
            new("3 seconds", 3),
            new("5 seconds", 5),
            new("10 seconds", 10)
        };

        public int LockScreenDelaySeconds
        {
            get => _settings.LockScreenDelaySeconds;
            set
            {
                if (_settings.LockScreenDelaySeconds != value)
                {
                    _settings.LockScreenDelaySeconds = Math.Clamp(value, 0, 60);
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(LockDelayDisplayText));
                    SaveSettings();
                }
            }
        }

        public string LockDelayDisplayText => LockScreenDelaySeconds == 0 ? "Instant" : $"{LockScreenDelaySeconds}s delay";

        public record InputDelayOption(string DisplayName, int Seconds);

        public static IReadOnlyList<InputDelayOption> InputDelayOptions { get; } = new List<InputDelayOption>
        {
            new("Instant (No delay)", 0),
            new("1 second", 1),
            new("3 seconds", 3),
            new("5 seconds", 5)
        };

        public int MonitorInputSwitchDelaySeconds
        {
            get => _settings.MonitorInputSwitchDelaySeconds;
            set
            {
                if (_settings.MonitorInputSwitchDelaySeconds != value)
                {
                    _settings.MonitorInputSwitchDelaySeconds = Math.Clamp(value, 0, 30);
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public record SleepDurationOption(string DisplayName, int Minutes);

        public static IReadOnlyList<SleepDurationOption> SleepDurationOptions { get; } = new List<SleepDurationOption>
        {
            new("30 min", 30),
            new("1h", 60),
            new("2h", 120),
            new("4h", 240),
            new("8h", 480),
            new("forever", 0)
        };

        public int PreventSleepDurationMinutes
        {
            get => _settings.PreventSleepDurationMinutes;
            set
            {
                if (_settings.PreventSleepDurationMinutes != value)
                {
                    _settings.PreventSleepDurationMinutes = value;
                    OnPropertyChanged();
                    SaveSettings();
                    if (PreventSleep)
                    {
                        UpdateExecutionState();
                    }
                }
            }
        }

        public record TrayDoubleClickOption(string DisplayName, int Value);

        public static IReadOnlyList<TrayDoubleClickOption> TrayDoubleClickOptions { get; } = new List<TrayDoubleClickOption>
        {
            new("Toggle Dark / Light Mode", 0),
            new("Open Main Window", 1)
        };

        public int TrayDoubleClickAction
        {
            get => _settings.TrayDoubleClickAction;
            set
            {
                if (_settings.TrayDoubleClickAction != value)
                {
                    _settings.TrayDoubleClickAction = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public event Action<bool>? TrayScrollSettingChanged;

        public bool EnableTrayScrollBrightness
        {
            get => _settings.EnableTrayScrollBrightness;
            set
            {
                if (_settings.EnableTrayScrollBrightness != value)
                {
                    _settings.EnableTrayScrollBrightness = value;
                    OnPropertyChanged();
                    SaveSettings();
                    TrayScrollSettingChanged?.Invoke(value);
                }
            }
        }

        public event Action? ShortcutsConfigChanged;

        public bool EnableGlobalShortcuts
        {
            get => _settings.EnableGlobalShortcuts;
            set
            {
                if (_settings.EnableGlobalShortcuts != value)
                {
                    _settings.EnableGlobalShortcuts = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(LockAndTurnOffToolTip));
                    SaveSettings();
                    ShortcutsConfigChanged?.Invoke();
                }
            }
        }

        public string DarkModeShortcut
        {
            get => _settings.DarkModeShortcut ?? "Ctrl+Alt+D";
            set
            {
                if (_settings.DarkModeShortcut != value)
                {
                    _settings.DarkModeShortcut = value;
                    OnPropertyChanged();
                    SaveSettings();
                    ShortcutsConfigChanged?.Invoke();
                }
            }
        }

        public string LightModeShortcut
        {
            get => _settings.LightModeShortcut ?? "Ctrl+Alt+L";
            set
            {
                if (_settings.LightModeShortcut != value)
                {
                    _settings.LightModeShortcut = value;
                    OnPropertyChanged();
                    SaveSettings();
                    ShortcutsConfigChanged?.Invoke();
                }
            }
        }

        public string ToggleThemeShortcut
        {
            get => _settings.ToggleThemeShortcut ?? "Ctrl+Alt+T";
            set
            {
                if (_settings.ToggleThemeShortcut != value)
                {
                    _settings.ToggleThemeShortcut = value;
                    OnPropertyChanged();
                    SaveSettings();
                    ShortcutsConfigChanged?.Invoke();
                }
            }
        }

        public string LockAndTurnOffShortcut
        {
            get => _settings.LockAndTurnOffShortcut ?? "Win+J";
            set
            {
                if (_settings.LockAndTurnOffShortcut != value)
                {
                    _settings.LockAndTurnOffShortcut = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(LockAndTurnOffToolTip));
                    SaveSettings();
                    ShortcutsConfigChanged?.Invoke();
                }
            }
        }

        public string LockAndTurnOffToolTip
        {
            get
            {
                if (EnableGlobalShortcuts && !string.IsNullOrWhiteSpace(LockAndTurnOffShortcut) && !LockAndTurnOffShortcut.Equals("None", StringComparison.OrdinalIgnoreCase))
                {
                    return $"Lock Workstation & Turn Off Monitors ({LockAndTurnOffShortcut})";
                }
                return "Lock Workstation & Turn Off Monitors";
            }
        }

        public string BrightnessUpShortcut
        {
            get => _settings.BrightnessUpShortcut ?? "Ctrl+Alt+Up";
            set
            {
                if (_settings.BrightnessUpShortcut != value)
                {
                    _settings.BrightnessUpShortcut = value;
                    OnPropertyChanged();
                    SaveSettings();
                    ShortcutsConfigChanged?.Invoke();
                }
            }
        }

        public string BrightnessDownShortcut
        {
            get => _settings.BrightnessDownShortcut ?? "Ctrl+Alt+Down";
            set
            {
                if (_settings.BrightnessDownShortcut != value)
                {
                    _settings.BrightnessDownShortcut = value;
                    OnPropertyChanged();
                    SaveSettings();
                    ShortcutsConfigChanged?.Invoke();
                }
            }
        }

        public static IReadOnlyList<int> BrightnessStepOptions { get; } = new[] { 1, 2, 5, 10 };

        public int BrightnessStep
        {
            get => _settings.BrightnessStep > 0 ? _settings.BrightnessStep : 5;
            set
            {
                if (_settings.BrightnessStep != value)
                {
                    _settings.BrightnessStep = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public bool LogitechKeysEnabled
        {
            get => _settings.LogitechKeysEnabled;
            set
            {
                if (value == _settings.LogitechKeysEnabled) return;
                _settings.LogitechKeysEnabled = value;
                _keyboard.Enable(value);
                if (value) _ = PrepareBrightnessKeysAsync();
                OnPropertyChanged();
                SaveSettings();
            }
        }

        public bool SyncLaptopBrightnessKeys
        {
            get => _settings.SyncLaptopBrightnessKeys;
            set
            {
                if (_settings.SyncLaptopBrightnessKeys != value)
                {
                    _settings.SyncLaptopBrightnessKeys = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public bool EnableBrightnessOsd
        {
            get => _settings.EnableBrightnessOsd;
            set
            {
                if (_settings.EnableBrightnessOsd != value)
                {
                    _settings.EnableBrightnessOsd = value;
                    OnPropertyChanged();
                    SaveSettings();
                }
            }
        }

        public event Action<uint>? BrightnessStepped;

        private void SetObservedBrightness(MonitorInfo monitor, uint brightness)
        {
            bool previous = _isUpdatingIndividualBrightness;
            _isUpdatingIndividualBrightness = true;
            try { monitor.CurrentBrightness = brightness; }
            finally { _isUpdatingIndividualBrightness = previous; }
        }

        public void StepMasterBrightness(bool increase)
        {
            int step = BrightnessStep;
            long target = increase ? (long)_masterBrightness + step : (long)_masterBrightness - step;
            uint newBrightness = (uint)Math.Clamp(target, 0, 100);
            MasterBrightness = newBrightness;
            if (_refreshingForKeys) _pendingKeyTarget = newBrightness;
            App.Log($"[Brightness] Key target {newBrightness}%, external displays {Monitors.Count(m => m.IsActive && m.Type == MonitorType.DdcCi)}");
            BrightnessStepped?.Invoke(newBrightness);
        }

        private void OnInternalBrightnessChanged(object? sender, uint newBrightness)
        {
            if (!SyncLaptopBrightnessKeys || Volatile.Read(ref _disposed) != 0) return;

            System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                App.LogDebug($"[MainViewModel] Laptop hardware brightness event received: {newBrightness}%");

                var internalMon = Monitors.FirstOrDefault(m => m.Type == MonitorType.WmiInternal);
                if (internalMon != null)
                {
                    _monitorService.ObserveBrightness(internalMon, newBrightness);
                    SetObservedBrightness(internalMon, newBrightness);
                }

                if (IsMonitorsLinked)
                {
                    _masterBrightness = newBrightness;
                    OnPropertyChanged(nameof(MasterBrightness));
                    OnPropertyChanged(nameof(MasterBrightnessText));

                    foreach (var mon in Monitors)
                    {
                        if (mon.Type == MonitorType.DdcCi && mon.IsActive)
                        {
                            SetObservedBrightness(mon, newBrightness);
                            _monitorService.SetBrightness(mon, newBrightness);
                        }
                    }
                }

                BrightnessStepped?.Invoke(newBrightness);
            });
        }

        public void ResetShortcutsToDefaults()
        {
            _settings.EnableGlobalShortcuts = true;
            _settings.DarkModeShortcut = "Ctrl+Alt+D";
            _settings.LightModeShortcut = "Ctrl+Alt+L";
            _settings.ToggleThemeShortcut = "Ctrl+Alt+T";
            _settings.LockAndTurnOffShortcut = "Win+J";
            _settings.BrightnessUpShortcut = "Ctrl+Alt+Up";
            _settings.BrightnessDownShortcut = "Ctrl+Alt+Down";
            _settings.BrightnessStep = 5;
            _settings.LogitechKeysEnabled = false;
            _keyboard.Enable(false);
            OnPropertyChanged(nameof(LogitechKeysEnabled));
            _settings.SyncLaptopBrightnessKeys = true;
            _settings.EnableBrightnessOsd = true;
            OnPropertyChanged(nameof(EnableGlobalShortcuts));
            OnPropertyChanged(nameof(DarkModeShortcut));
            OnPropertyChanged(nameof(LightModeShortcut));
            OnPropertyChanged(nameof(ToggleThemeShortcut));
            OnPropertyChanged(nameof(LockAndTurnOffShortcut));
            OnPropertyChanged(nameof(BrightnessUpShortcut));
            OnPropertyChanged(nameof(BrightnessDownShortcut));
            OnPropertyChanged(nameof(BrightnessStep));
            OnPropertyChanged(nameof(SyncLaptopBrightnessKeys));
            OnPropertyChanged(nameof(EnableBrightnessOsd));
            OnPropertyChanged(nameof(LockAndTurnOffToolTip));
            SaveSettings();
            ShortcutsConfigChanged?.Invoke();
        }

        public string AppVersionText
        {
            get
            {
                var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
                return version != null
                    ? $"Luminark v{version.Major}.{version.Minor}.{version.Build}"
                    : "Luminark";
            }
        }

        private System.Windows.Threading.DispatcherTimer? _preventSleepTimer;
        private System.Threading.Timer? _backgroundHeartbeatTimer;
        private DateTime? _preventSleepExpiry;
        private IntPtr _powerRequestHandle = IntPtr.Zero;
        private bool _powerRequestSystemSet = false;
        private bool _powerRequestDisplaySet = false;
        private bool _powerRequestExecutionSet = false;
        private bool _powerRequestAwayModeSet = false;
        private bool _isWorkstationLocked = false;
        private uint? _savedLockTimeoutAc = null;
        private uint? _savedLockTimeoutDc = null;
        private uint? _savedVideoIdleAc = null;
        private uint? _savedVideoIdleDc = null;
        private readonly object _lockTimeoutLock = new();

        private void RestoreLockDisplayTimeout()
        {
            lock (_lockTimeoutLock)
            {
                if (_savedLockTimeoutAc.HasValue && _savedLockTimeoutDc.HasValue)
                {
                    uint ac = _savedLockTimeoutAc.Value;
                    uint dc = _savedLockTimeoutDc.Value;
                    uint? idleAc = _savedVideoIdleAc;
                    uint? idleDc = _savedVideoIdleDc;
                    _savedLockTimeoutAc = null;
                    _savedLockTimeoutDc = null;
                    _savedVideoIdleAc = null;
                    _savedVideoIdleDc = null;
                    NativeMethods.RestoreConsoleLockDisplayTimeout(ac, dc, idleAc, idleDc);
                    App.Log($"[Power] Restored VIDEOCONLOCK to AC={ac}s, DC={dc}s (VIDEOIDLE AC={idleAc}s, DC={idleDc}s)");
                }
            }
        }

        public string PreventSleepRemainingText
        {
            get
            {
                if (!PreventSleep || _preventSleepExpiry == null) return string.Empty;
                var remaining = _preventSleepExpiry.Value - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) return "(expiring...)";
                if (remaining.TotalHours >= 1)
                {
                    return $"({Math.Floor(remaining.TotalHours)}h {remaining.Minutes}m left)";
                }
                return $"({Math.Max(1, (int)remaining.TotalMinutes)}m left)";
            }
        }

        public bool PreventSleep
        {
            get => _settings.PreventSleep;
            set
            {
                if (_settings.PreventSleep != value)
                {
                    _settings.PreventSleep = value;
                    OnPropertyChanged();
                    UpdateExecutionState();
                    SaveSettings();
                }
            }
        }

        private void EnablePowerRequests()
        {
            try
            {
                if (_powerRequestHandle == IntPtr.Zero || _powerRequestHandle == new IntPtr(-1))
                {
                    var context = new NativeMethods.REASON_CONTEXT
                    {
                        Version = NativeMethods.POWER_REQUEST_CONTEXT_VERSION,
                        Flags = NativeMethods.POWER_REQUEST_CONTEXT_SIMPLE_STRING,
                        SimpleReasonString = "Luminark: Prevent Sleep"
                    };

                    _powerRequestHandle = NativeMethods.PowerCreateRequest(ref context);
                    if (_powerRequestHandle == IntPtr.Zero || _powerRequestHandle == new IntPtr(-1))
                    {
                        int err = Marshal.GetLastWin32Error();
                        App.Log($"[Power] PowerCreateRequest failed with error: {err}");
                        _powerRequestHandle = IntPtr.Zero;
                    }
                    else
                    {
                        App.Log($"[Power] PowerCreateRequest created handle: {_powerRequestHandle}");
                    }
                }

                if (_powerRequestHandle != IntPtr.Zero)
                {
                    // 1. Keep system awake (always when PreventSleep is active)
                    if (!_powerRequestSystemSet)
                    {
                        _powerRequestSystemSet = NativeMethods.PowerSetRequest(_powerRequestHandle, NativeMethods.POWER_REQUEST_TYPE.PowerRequestSystemRequired);
                        App.Log($"[Power] PowerSetRequest(SystemRequired): {_powerRequestSystemSet}");
                    }

                    // 2. Prevent Desktop Activity Moderator (DAM) suspension during Connected Standby
                    if (!_powerRequestExecutionSet)
                    {
                        _powerRequestExecutionSet = NativeMethods.PowerSetRequest(_powerRequestHandle, NativeMethods.POWER_REQUEST_TYPE.PowerRequestExecutionRequired);
                        App.Log($"[Power] PowerSetRequest(ExecutionRequired): {_powerRequestExecutionSet}");
                    }

                    // 3. Request Away Mode so sleep commands (like SC_MONITORPOWER or SleepButton) keep the system awake and running
                    if (!_powerRequestAwayModeSet)
                    {
                        _powerRequestAwayModeSet = NativeMethods.PowerSetRequest(_powerRequestHandle, NativeMethods.POWER_REQUEST_TYPE.PowerRequestAwayModeRequired);
                        App.Log($"[Power] PowerSetRequest(AwayModeRequired): {_powerRequestAwayModeSet}");
                    }

                    // 4. Always keep display required while PreventSleep is active.
                    // On S0 Modern Standby laptops, allowing the display pipeline to power down
                    // 4. Request display only when workstation is NOT locked.
                    // On S0 Modern Standby laptops, holding DisplayRequired while locked prevents
                    // the screen from ever turning off. When locked, we omit DisplayRequired so
                    // Windows lock screen timeout powers down displays while SystemRequired and
                    // ExecutionRequired keep the machine awake.
                    if (!_isWorkstationLocked)
                    {
                        if (!_powerRequestDisplaySet)
                        {
                            _powerRequestDisplaySet = NativeMethods.PowerSetRequest(_powerRequestHandle, NativeMethods.POWER_REQUEST_TYPE.PowerRequestDisplayRequired);
                            App.Log($"[Power] PowerSetRequest(DisplayRequired): {_powerRequestDisplaySet}");
                        }
                    }
                    else
                    {
                        if (_powerRequestDisplaySet)
                        {
                            NativeMethods.PowerClearRequest(_powerRequestHandle, NativeMethods.POWER_REQUEST_TYPE.PowerRequestDisplayRequired);
                            _powerRequestDisplaySet = false;
                            App.Log("[Power] Cleared PowerRequestDisplayRequired (workstation is locked)");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                App.Log($"[Power] EnablePowerRequests error: {ex.Message}");
            }
        }

        private void DisablePowerRequests()
        {
            try
            {
                if (_powerRequestHandle != IntPtr.Zero && _powerRequestHandle != new IntPtr(-1))
                {
                    if (_powerRequestDisplaySet)
                    {
                        NativeMethods.PowerClearRequest(_powerRequestHandle, NativeMethods.POWER_REQUEST_TYPE.PowerRequestDisplayRequired);
                        _powerRequestDisplaySet = false;
                    }
                    if (_powerRequestAwayModeSet)
                    {
                        NativeMethods.PowerClearRequest(_powerRequestHandle, NativeMethods.POWER_REQUEST_TYPE.PowerRequestAwayModeRequired);
                        _powerRequestAwayModeSet = false;
                    }
                    if (_powerRequestSystemSet)
                    {
                        NativeMethods.PowerClearRequest(_powerRequestHandle, NativeMethods.POWER_REQUEST_TYPE.PowerRequestSystemRequired);
                        _powerRequestSystemSet = false;
                    }
                    if (_powerRequestExecutionSet)
                    {
                        NativeMethods.PowerClearRequest(_powerRequestHandle, NativeMethods.POWER_REQUEST_TYPE.PowerRequestExecutionRequired);
                        _powerRequestExecutionSet = false;
                    }

                    NativeMethods.CloseHandle(_powerRequestHandle);
                    App.Log($"[Power] Power requests cleared and handle {_powerRequestHandle} closed");
                }
            }
            catch (Exception ex)
            {
                App.Log($"[Power] DisablePowerRequests error: {ex.Message}");
            }
            finally
            {
                _powerRequestHandle = IntPtr.Zero;
                _powerRequestSystemSet = false;
                _powerRequestDisplaySet = false;
                _powerRequestExecutionSet = false;
                _powerRequestAwayModeSet = false;
            }
        }

        private void ApplyUiThreadExecutionState(NativeMethods.EXECUTION_STATE esFlags)
        {
            var disp = System.Windows.Application.Current?.Dispatcher;
            if (disp != null && !disp.CheckAccess())
            {
                disp.BeginInvoke(() =>
                {
                    if (Volatile.Read(ref _disposed) != 0) return;
                    var res = NativeMethods.SetThreadExecutionState(esFlags);
                    App.LogDebug($"[Power] SetThreadExecutionState on UI thread (locked={_isWorkstationLocked}) returned {res}");
                });
            }
            else
            {
                var res = NativeMethods.SetThreadExecutionState(esFlags);
                App.LogDebug($"[Power] SetThreadExecutionState on UI thread (locked={_isWorkstationLocked}) returned {res}");
            }
        }

        public void ReapplyAwakeState()
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                dispatcher.BeginInvoke(ReapplyAwakeState);
                return;
            }
            if (_isWorkstationLocked && _consoleDisplayState == 1 && !NativeMethods.IsWorkstationLocked())
            {
                _isWorkstationLocked = false;
                App.Log("[Power] Workstation detected unlocked during awake reapply -> syncing state");
                RestoreLockDisplayTimeout();
            }

            if (_settings.PreventSleep)
            {
                // 1. Ensure kernel power requests are active (modern Windows 10/11 & S0 Modern Standby)
                if (_powerRequestHandle == IntPtr.Zero || !_powerRequestSystemSet || !_powerRequestExecutionSet || !_powerRequestAwayModeSet || (!_isWorkstationLocked && !_powerRequestDisplaySet))
                {
                    EnablePowerRequests();
                }
                else if (_isWorkstationLocked && _powerRequestDisplaySet)
                {
                    NativeMethods.PowerClearRequest(_powerRequestHandle, NativeMethods.POWER_REQUEST_TYPE.PowerRequestDisplayRequired);
                    _powerRequestDisplaySet = false;
                    App.Log("[Power] Cleared PowerRequestDisplayRequired on reapply (workstation is locked)");
                }

                // 2. Reaffirm thread execution state strictly on the main UI thread.
                // SetThreadExecutionState is per-thread in Windows; calling it on ThreadPool threads
                // would leave orphaned ES_DISPLAY_REQUIRED holds in the kernel that block display turn-off.
                var esFlags = NativeMethods.EXECUTION_STATE.ES_CONTINUOUS |
                              NativeMethods.EXECUTION_STATE.ES_SYSTEM_REQUIRED |
                              NativeMethods.EXECUTION_STATE.ES_AWAYMODE_REQUIRED;

                if (!_isWorkstationLocked)
                {
                    esFlags |= NativeMethods.EXECUTION_STATE.ES_DISPLAY_REQUIRED;
                }

                ApplyUiThreadExecutionState(esFlags);
            }
        }

        public void UpdateExecutionState()
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            try
            {
                if (_settings.PreventSleep)
                {
                    App.Log($"[Power] Activating Prevent Sleep (duration={_settings.PreventSleepDurationMinutes}m, locked={_isWorkstationLocked})");

                    // 1. Kernel Power Request (modern Windows 10/11 & S0 Modern Standby)
                    EnablePowerRequests();

                    // 2. Thread Execution State (strictly on UI thread)
                    var esFlags = NativeMethods.EXECUTION_STATE.ES_CONTINUOUS |
                                  NativeMethods.EXECUTION_STATE.ES_SYSTEM_REQUIRED |
                                  NativeMethods.EXECUTION_STATE.ES_AWAYMODE_REQUIRED;
                    if (!_isWorkstationLocked)
                    {
                        esFlags |= NativeMethods.EXECUTION_STATE.ES_DISPLAY_REQUIRED;
                    }

                    ApplyUiThreadExecutionState(esFlags);

                    if (_settings.PreventSleepDurationMinutes > 0)
                    {
                        _preventSleepExpiry = DateTime.UtcNow.AddMinutes(_settings.PreventSleepDurationMinutes);
                    }
                    else
                    {
                        _preventSleepExpiry = null;
                    }

                    StartPreventSleepTimer();
                }
                else
                {
                    StopPreventSleepTimer();
                    _preventSleepExpiry = null;
                    App.Log("[Power] Deactivating Prevent Sleep: restoring normal power state");

                    // 1. Clear kernel power requests
                    DisablePowerRequests();

                    // 2. Clear thread execution state on UI thread
                    ApplyUiThreadExecutionState(NativeMethods.EXECUTION_STATE.ES_CONTINUOUS);
                }
                OnPropertyChanged(nameof(PreventSleepRemainingText));
            }
            catch (Exception ex)
            {
                App.Log($"[Power] UpdateExecutionState error: {ex.Message}");
            }
        }

        private void StartPreventSleepTimer()
        {
            if (_backgroundHeartbeatTimer == null)
            {
                _backgroundHeartbeatTimer = new System.Threading.Timer(_ =>
                {
                    if (PreventSleep)
                    {
                        ReapplyAwakeState();
                    }
                }, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
            }

            if (_preventSleepExpiry != null)
            {
                if (_preventSleepTimer == null)
                {
                    _preventSleepTimer = new System.Windows.Threading.DispatcherTimer
                    {
                        Interval = TimeSpan.FromSeconds(1)
                    };
                    _preventSleepTimer.Tick += (s, e) =>
                    {
                        if (!PreventSleep || _preventSleepExpiry == null)
                        {
                            _preventSleepTimer?.Stop();
                            return;
                        }

                        if (DateTime.UtcNow >= _preventSleepExpiry.Value)
                        {
                            App.Log($"[Power] Prevent sleep duration ({_settings.PreventSleepDurationMinutes}m) elapsed. Restoring normal sleep.");
                            PreventSleep = false;
                        }
                        else
                        {
                            OnPropertyChanged(nameof(PreventSleepRemainingText));
                        }
                    };
                }
                _preventSleepTimer.Start();
            }
            else
            {
                _preventSleepTimer?.Stop();
            }
        }

        private void StopPreventSleepTimer()
        {
            _preventSleepTimer?.Stop();
            _backgroundHeartbeatTimer?.Dispose();
            _backgroundHeartbeatTimer = null;
        }

        public string AutomationModeText
        {
            get
            {
                if (_settings.SyncWithNightLight)
                {
                    return _settings.NightLightSyncMode switch
                    {
                        1 => "Following Sunset & Sunrise",
                        _ => "Following Windows Night Light"
                    };
                }
                if (_settings.AutoThemeEnabled)
                {
                    return "Active Daily Schedule";
                }
                return _settings.AutoBrightnessEnabled ? "Scheduled brightness" : "Manual control";
            }
        }

        public string AutomationModeIcon
        {
            get
            {
                if (_settings.SyncWithNightLight) return "\uE708"; // Sun/Moon
                if (_settings.AutoThemeEnabled) return "\uE823"; // Clock
                return "\uE713"; // Settings
            }
        }

        public string NextToggleStatusText
        {
            get
            {
                var now = DateTime.Now.TimeOfDay;
                if (_settings.SyncWithNightLight)
                {
                    var info = _nightLightService.GetNightLightInfo();
                    if (_settings.NightLightSyncMode == 0)
                    {
                        if (info.ScheduleEnabled && info.CustomHours &&
                            info.ScheduleStart is TimeSpan start && info.ScheduleEnd is TimeSpan end)
                        {
                            return NightLightService.IsTimeBetween(now, start, end)
                                ? $"Night Light schedule ends at {end:hh\\:mm}"
                                : $"Night Light schedule starts at {start:hh\\:mm}";
                        }
                        if (!info.ScheduleEnabled) return NightLightStatusText;
                    }
                    if (info.Sunset.HasValue && info.Sunrise.HasValue)
                    {
                        var dayStart = info.Sunrise.Value;
                        var nightStart = info.Sunset.Value;
                        bool isDay = ScheduleService.IsDaytime(now, dayStart, nightStart);
                        return isDay
                            ? $"Next: Dark Mode at Sunset ({nightStart.Hours:D2}:{nightStart.Minutes:D2})"
                            : $"Next: Light Mode at Sunrise ({dayStart.Hours:D2}:{dayStart.Minutes:D2})";
                    }

                    bool active = _nightLightService.IsNightLightActive();
                    return active
                        ? "Night Light active (Dark Mode on)"
                        : "Night Light inactive (Light Mode on)";
                }

                if (_settings.AutoThemeEnabled)
                {
                    bool isDay = ScheduleService.IsDaytime(now, _settings.DayTime, _settings.NightTime);
                    return isDay
                        ? $"Next: Dark Mode at {_settings.NightTime.Hours:D2}:{_settings.NightTime.Minutes:D2}"
                        : $"Next: Light Mode at {_settings.DayTime.Hours:D2}:{_settings.DayTime.Minutes:D2}";
                }

                if (_settings.AutoBrightnessEnabled)
                {
                    bool day = ScheduleService.IsDaytime(now, _settings.DayTime, _settings.NightTime);
                    var time = day ? _settings.NightTime : _settings.DayTime;
                    uint level = day ? _settings.NightBrightness : _settings.DayBrightness;
                    return $"Brightness changes to {level}% at {time:hh\\:mm}";
                }
                return "No scheduled changes";
            }
        }

        private System.Windows.Threading.DispatcherTimer? _lockCountdownTimer;
        private int _lockCountdownRemaining = 0;
        private bool _isLockingCountdown = false;

        public bool IsLockingCountdown
        {
            get => _isLockingCountdown;
            set
            {
                if (_isLockingCountdown != value)
                {
                    _isLockingCountdown = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(IsNotLockingCountdown));
                }
            }
        }

        public bool IsNotLockingCountdown => !IsLockingCountdown;

        public int LockCountdownRemaining
        {
            get => _lockCountdownRemaining;
            set
            {
                if (_lockCountdownRemaining != value)
                {
                    _lockCountdownRemaining = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(LockCountdownText));
                }
            }
        }

        public string LockCountdownText => $"Locking in {LockCountdownRemaining}s... [Cancel]";

        public void StartLockAndTurnOff()
        {
            if (LockScreenDelaySeconds <= 0)
            {
                ExecuteLockAndTurnOff();
                return;
            }

            LockCountdownRemaining = LockScreenDelaySeconds;
            IsLockingCountdown = true;

            _lockCountdownTimer?.Stop();
            _lockCountdownTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _lockCountdownTimer.Tick += (s, e) =>
            {
                LockCountdownRemaining--;
                if (LockCountdownRemaining <= 0)
                {
                    _lockCountdownTimer.Stop();
                    IsLockingCountdown = false;
                    ExecuteLockAndTurnOff();
                }
            };
            _lockCountdownTimer.Start();
        }

        public void CancelLockCountdown()
        {
            _lockCountdownTimer?.Stop();
            IsLockingCountdown = false;
        }

        public void ExecuteLockAndTurnOff()
        {
            App.Log($"[MainViewModel] Executing LockWorkStation and powering off monitors (PreventSleep={PreventSleep})");

            _isWorkstationLocked = true;

            // Cancel any pending display refresh or previous lock power-off sequence
            try
            {
                _displayChangeCts?.Cancel();
                _displayChangeCts?.Dispose();
                _displayChangeCts = null;
            }
            catch { }

            try
            {
                _lockPowerOffCts?.Cancel();
                _lockPowerOffCts?.Dispose();
            }
            catch { }

            _lockPowerOffCts = new System.Threading.CancellationTokenSource();
            var lockToken = _lockPowerOffCts.Token;

            // 1. If PreventSleep is active, immediately reapply awake state to clear DisplayRequired
            // on both the kernel PowerRequest object and the UI thread's ExecutionState,
            // while keeping SystemRequired, ExecutionRequired, and AwayModeRequired active.
            if (PreventSleep)
            {
                ReapplyAwakeState();
            }

            // 2. Configure Windows Console Lock Display Off Timeout (VIDEOCONLOCK) and Video Idle (VIDEOIDLE) to 1 second.
            // Keep both at 1s for the duration of the lock session (restored on SessionUnlock or Dispose)
            // because Windows 11 LogonUI and Windows Hello hold the display active for ~5-8 seconds on lock;
            // restoring VIDEOCONLOCK prematurely at 5s cancels the display power-down before it ever fires.
            lock (_lockTimeoutLock)
            {
                if (NativeMethods.SetConsoleLockDisplayTimeout(1, out uint origAc, out uint origDc, out uint origIdleAc, out uint origIdleDc))
                {
                    if (!_savedLockTimeoutAc.HasValue)
                    {
                        _savedLockTimeoutAc = origAc > 5 ? origAc : 60u;
                        _savedLockTimeoutDc = origDc > 5 ? origDc : 60u;
                        _savedVideoIdleAc = (origIdleAc == 0 || origIdleAc > 5) ? origIdleAc : 300u;
                        _savedVideoIdleDc = (origIdleDc == 0 || origIdleDc > 5) ? origIdleDc : 180u;
                    }
                    App.Log($"[Power] Set VIDEOCONLOCK & VIDEOIDLE to 1s (saved ConLock: AC={_savedLockTimeoutAc}s/DC={_savedLockTimeoutDc}s, VideoIdle: AC={_savedVideoIdleAc}s/DC={_savedVideoIdleDc}s)");
                }
            }

            // 3. Lock workstation
            try
            {
                NativeMethods.LockWorkStation();
            }
            catch (Exception ex)
            {
                App.Log($"[MainViewModel] LockWorkStation error: {ex.Message}");
            }

            // 4. Schedule post-lock display power-down waves after LockWorkStation and LogonUI settle.
            // Do NOT send DDC/CI VCP 0xD6 power-off commands to external monitors: letting Windows drop the video signal
            // natively via VIDEOCONLOCK / SC_MONITORPOWER allows external USB-C / DP / HDMI monitors (such as 42" LG 4K displays)
            // to enter their native hardware standby cleanly and wake automatically when video signal returns, without wedging
            // the monitor's internal scaler or USB-C PD / DP Alt-Mode controller.
            bool preventSleepSnapshot = PreventSleep;
            bool isDesktop = false;
            try
            {
                isDesktop = System.Windows.Forms.SystemInformation.PowerStatus.BatteryChargeStatus
                    .HasFlag(System.Windows.Forms.BatteryChargeStatus.NoSystemBattery);
            }
            catch { }

            System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    // Wave 1 (1.2s): After initial LockWorkStation transition
                    await System.Threading.Tasks.Task.Delay(1200, lockToken);
                    if (lockToken.IsCancellationRequested || !_isWorkstationLocked || _consoleDisplayState == 0) return;

                    NativeMethods.ReapplyActivePowerScheme();
                    if (!preventSleepSnapshot || isDesktop)
                    {
                        NativeMethods.PostMessage((IntPtr)NativeMethods.HWND_BROADCAST, NativeMethods.WM_SYSCOMMAND, (IntPtr)NativeMethods.SC_MONITORPOWER, (IntPtr)2);
                        App.Log($"[Power] Wave 1 (1.2s): Broadcast SC_MONITORPOWER(2) (PreventSleep={preventSleepSnapshot}, isDesktop={isDesktop})");
                    }

                    // Wave 2 (4.0s): Only if displays have not yet powered down while LogonUI / Windows Hello initialized
                    await System.Threading.Tasks.Task.Delay(2800, lockToken);
                    if (lockToken.IsCancellationRequested || !_isWorkstationLocked || _consoleDisplayState == 0) return;

                    NativeMethods.ReapplyActivePowerScheme();
                    if (!preventSleepSnapshot || isDesktop)
                    {
                        NativeMethods.PostMessage((IntPtr)NativeMethods.HWND_BROADCAST, NativeMethods.WM_SYSCOMMAND, (IntPtr)NativeMethods.SC_MONITORPOWER, (IntPtr)2);
                        App.Log($"[Power] Wave 2 (4.0s): Broadcast SC_MONITORPOWER(2) (PreventSleep={preventSleepSnapshot}, isDesktop={isDesktop})");
                    }

                    // Fallback (10.0s total): Restore VIDEOCONLOCK and VIDEOIDLE to normal values even if GUID_CONSOLE_DISPLAY_STATE
                    // notification was not yet received, ensuring lock screen wake-up always has the full timeout for USB-C link training.
                    await System.Threading.Tasks.Task.Delay(6000, lockToken);
                    RestoreLockDisplayTimeout();
                }
                catch (System.OperationCanceledException)
                {
                    // Cancelled because displays powered off (state == 0) or user unlocked the session
                }
                catch (Exception ex)
                {
                    App.Log($"[MainViewModel] Post-lock display power-off error: {ex.Message}");
                }
            }, lockToken);
        }

        #endregion

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
            if (propertyName is nameof(SyncWithNightLight) or nameof(NightLightSyncMode) or
                nameof(AutoThemeEnabled) or nameof(AutoBrightnessEnabled))
            {
                OnPropertyChanged(nameof(AutomationModeText));
                OnPropertyChanged(nameof(AutomationModeIcon));
                OnPropertyChanged(nameof(NextToggleStatusText));
            }
            else if (propertyName is nameof(DayTimeDisplay) or nameof(NightTimeDisplay))
                OnPropertyChanged(nameof(NextToggleStatusText));
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _keyboard?.Dispose();
            try
            {
                Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
                Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch;
                _monitorService.InternalBrightnessChanged -= OnInternalBrightnessChanged;
                _themeService.ThemeChanged -= OnThemeChanged;
                _nightLightService.StateChanged -= OnNightLightStateChanged;
                _scheduleService.ScheduleTriggered -= OnScheduleTriggered;
                foreach (var monitor in Monitors) monitor.CancelInputSwitch();
                try { _displayChangeCts?.Cancel(); _displayChangeCts?.Dispose(); } catch { }
                try { _lockPowerOffCts?.Cancel(); _lockPowerOffCts?.Dispose(); } catch { }
                StopPreventSleepTimer();
                DisablePowerRequests();
                NativeMethods.SetThreadExecutionState(NativeMethods.EXECUTION_STATE.ES_CONTINUOUS);
                RestoreLockDisplayTimeout();
            }
            catch { }
        }
    }
}
