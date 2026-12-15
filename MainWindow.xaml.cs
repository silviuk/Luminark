using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Linq;
using System.Windows;
using System.Windows.Forms;
using Lumina.Services;
using Lumina.ViewModels;
using Wpf.Ui.Controls;

namespace Lumina
{
    public partial class MainWindow : Window
    {
        private readonly MainViewModel _viewModel;
        private System.Windows.Forms.NotifyIcon? _notifyIcon;
        private TrayFlyoutWindow? _flyoutWindow;
        private BrightnessOsdWindow? _osdWindow;
        private TrayScrollHook? _scrollHook;
        private HotkeyService? _hotkeyService;
        private LogitechBrightnessKeys? _logitechBrightnessKeys;
        private System.Windows.Threading.DispatcherTimer? _clickTimer;
        private System.Drawing.Point _lastClickPos;
        private bool _isExplicitExit = false;
        private bool _cleanupStarted;
        private bool _isSysCommandClose = false;

        private const int WM_CLOSE = 0x0010;
        private const int WM_QUERYENDSESSION = 0x0011;
        private const int WM_ENDSESSION = 0x0016;
        private const int WM_SYSCOMMAND = 0x0112;
        private const int SC_CLOSE = 0xF060;

        public List<int> HoursList { get; } = Enumerable.Range(0, 24).ToList();
        public List<int> MinutesList { get; } = Enumerable.Range(0, 60).ToList();

        public MainWindow(MainViewModel viewModel)
        {
            App.Log("[MainWindow] Constructor started");
            _viewModel = viewModel;
            DataContext = _viewModel;

            App.Log("[MainWindow] Calling InitializeComponent");
            InitializeComponent();
            App.Log("[MainWindow] InitializeComponent completed");

            try
            {
                var iconUri = new Uri("pack://application:,,,/assets/app.ico", UriKind.RelativeOrAbsolute);
                Icon = System.Windows.Media.Imaging.BitmapFrame.Create(iconUri);
            }
            catch (Exception ex)
            {
                App.Log($"[MainWindow] Could not load window icon from pack URI: {ex.Message}");
                try
                {
                    var fallbackPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "assets", "app.ico");
                    if (System.IO.File.Exists(fallbackPath))
                    {
                        Icon = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri(fallbackPath, UriKind.Absolute));
                    }
                }
                catch { }
            }

            _viewModel.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.IsLightTheme) ||
                    e.PropertyName == nameof(MainViewModel.IsSystemLightTheme))
                {
                    Dispatcher.Invoke(() =>
                    {
                        UpdateDwmTheme(_viewModel.IsLightTheme);
                        UpdateTrayIcon();
                    });
                }
            };

            InitTrayIcon();

            Loaded += (s, e) =>
            {
                App.Log($"[MainWindow] Loaded -> IsVisible={IsVisible}, ActualWidth={ActualWidth}, ActualHeight={ActualHeight}");
                Activate();
            };

        }

        private Icon? _currentTrayIcon;

        private void InitTrayIcon()
        {
            try
            {
                App.Log("[MainWindow] Creating System.Windows.Forms.NotifyIcon");
                _currentTrayIcon = IconHelper.CreateDynamicTrayIcon(_viewModel.IsLightTheme, _viewModel.IsSystemLightTheme);
                _notifyIcon = new System.Windows.Forms.NotifyIcon
                {
                    Text = $"Luminark ({_viewModel.MasterBrightness}%) - Display & Theme Manager",
                    Icon = _currentTrayIcon,
                    Visible = true
                };

                _scrollHook = new TrayScrollHook(_notifyIcon, _viewModel.EnableTrayScrollBrightness);
                _viewModel.TrayScrollSettingChanged += enabled =>
                {
                    if (_scrollHook != null)
                    {
                        _scrollHook.IsEnabled = enabled;
                    }
                };
                _scrollHook.Scrolled += steps =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        if (_cleanupStarted) return;
                        long step = 5L * steps;
                        long newBright = (long)_viewModel.MasterBrightness + step;
                        _viewModel.MasterBrightness = (uint)Math.Clamp(newBright, 0, 100);
                        if (_notifyIcon != null)
                        {
                            _notifyIcon.Text = $"Luminark ({_viewModel.MasterBrightness}%) - Display & Theme Manager";
                        }
                        if (_viewModel.EnableBrightnessOsd)
                        {
                            _osdWindow?.ShowBrightness(_viewModel.MasterBrightness);
                        }
                        App.LogDebug($"[MainWindow] Tray scroll -> MasterBrightness={_viewModel.MasterBrightness}%");
                    });
                };

                _osdWindow = new BrightnessOsdWindow();
                _viewModel.BrightnessStepped += b => Dispatcher.Invoke(() =>
                {
                    if (_viewModel.EnableBrightnessOsd)
                    {
                        _osdWindow?.ShowBrightness(b);
                    }
                });

                _flyoutWindow = new TrayFlyoutWindow(_viewModel, _scrollHook, () => ShowAndActivate());

                _clickTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(Math.Min(220, System.Windows.Forms.SystemInformation.DoubleClickTime))
                };
                _clickTimer.Tick += (s, e) =>
                {
                    _clickTimer.Stop();
                    Dispatcher.Invoke(() => _flyoutWindow?.ToggleVisibility(_lastClickPos));
                };

                _notifyIcon.MouseDown += (s, e) =>
                {
                    _lastClickPos = System.Windows.Forms.Cursor.Position;
                    _flyoutWindow?.SetAnchorPoint(_lastClickPos);
                };

                _notifyIcon.MouseClick += (s, e) =>
                {
                    if (e.Button == MouseButtons.Left)
                    {
                        _lastClickPos = System.Windows.Forms.Cursor.Position;
                        _flyoutWindow?.SetAnchorPoint(_lastClickPos);
                        _clickTimer.Stop();
                        _clickTimer.Start();
                    }
                };

                _notifyIcon.DoubleClick += (s, e) =>
                {
                    _clickTimer.Stop();
                    if (_viewModel.TrayDoubleClickAction == 1)
                    {
                        App.Log("[MainWindow] Double-click on tray icon -> ShowAndActivate");
                        Dispatcher.Invoke(() => ShowAndActivate());
                    }
                    else
                    {
                        App.Log("[MainWindow] Double-click on tray icon -> ToggleTheme");
                        Dispatcher.Invoke(() => _viewModel.ToggleTheme());
                    }
                };

                var contextMenu = new ContextMenuStrip();
                var openFlyoutItem = new ToolStripMenuItem("Quick Controls", null, (s, e) => Dispatcher.Invoke(() => _flyoutWindow?.ShowNearTray(_lastClickPos)));
                contextMenu.Items.Add(openFlyoutItem);

                var openItem = new ToolStripMenuItem("Open Luminark Settings", null, (s, e) => ShowAndActivate())
                {
                    Font = new Font(System.Drawing.SystemFonts.DefaultFont, System.Drawing.FontStyle.Bold)
                };
                contextMenu.Items.Add(openItem);

                contextMenu.Items.Add(new ToolStripSeparator());

                var toggleThemeItem = new ToolStripMenuItem("Toggle Dark / Light Mode", null, (s, e) =>
                {
                    Dispatcher.Invoke(() => _viewModel.ToggleTheme());
                });
                contextMenu.Items.Add(toggleThemeItem);

                var brightnessMenu = new ToolStripMenuItem("Master Brightness");
                brightnessMenu.DropDownItems.Add("100%", null, (s, e) => Dispatcher.Invoke(() => _viewModel.MasterBrightness = 100));
                brightnessMenu.DropDownItems.Add("75%", null, (s, e) => Dispatcher.Invoke(() => _viewModel.MasterBrightness = 75));
                brightnessMenu.DropDownItems.Add("50%", null, (s, e) => Dispatcher.Invoke(() => _viewModel.MasterBrightness = 50));
                brightnessMenu.DropDownItems.Add("25%", null, (s, e) => Dispatcher.Invoke(() => _viewModel.MasterBrightness = 25));
                contextMenu.Items.Add(brightnessMenu);

                var lockItem = new ToolStripMenuItem("Lock & Screen Off", null, (s, e) =>
                {
                    Dispatcher.Invoke(() => _viewModel.StartLockAndTurnOff());
                });
                contextMenu.Items.Add(lockItem);

                var redetectItem = new ToolStripMenuItem("Re-detect Displays", null, (s, e) =>
                {
                    _ = _viewModel.RefreshMonitorsAsync(forceRecreate: true);
                });
                contextMenu.Items.Add(redetectItem);

                contextMenu.Items.Add(new ToolStripSeparator());

                var exitItem = new ToolStripMenuItem("Exit Luminark", null, (s, e) =>
                {
                    App.Log("[MainWindow] Exit clicked from tray context menu");
                    PrepareExplicitExit();
                    System.Windows.Application.Current.Shutdown();
                });
                contextMenu.Items.Add(exitItem);

                contextMenu.Opening += (s, e) =>
                {
                    toggleThemeItem.ShortcutKeyDisplayString = _viewModel.EnableGlobalShortcuts && !string.Equals(_viewModel.ToggleThemeShortcut, "None", StringComparison.OrdinalIgnoreCase)
                        ? _viewModel.ToggleThemeShortcut
                        : string.Empty;
                    lockItem.ShortcutKeyDisplayString = _viewModel.EnableGlobalShortcuts && !string.Equals(_viewModel.LockAndTurnOffShortcut, "None", StringComparison.OrdinalIgnoreCase)
                        ? _viewModel.LockAndTurnOffShortcut
                        : string.Empty;
                };

                _notifyIcon.ContextMenuStrip = contextMenu;
                App.Log("[MainWindow] NotifyIcon created and configured successfully");
            }
            catch (Exception ex)
            {
                App.Log($"[MainWindow] Tray icon warning: {ex.Message}");
            }
        }

        private IntPtr _displayStateNotifyHandle = IntPtr.Zero;

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            try
            {
                var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                App.Log($"[MainWindow] OnSourceInitialized -> Handle={handle}");
                var source = System.Windows.Interop.HwndSource.FromHwnd(handle);
                source?.AddHook(WndProc);
                UpdateDwmTheme(_viewModel.IsLightTheme);

                Guid consoleDisplayGuid = NativeMethods.GUID_CONSOLE_DISPLAY_STATE;
                _displayStateNotifyHandle = NativeMethods.RegisterPowerSettingNotification(handle, ref consoleDisplayGuid, 0);

                _hotkeyService = new HotkeyService(_viewModel);
                _hotkeyService.Initialize(handle);
                _viewModel.ShortcutsConfigChanged += () =>
                {
                    Dispatcher.Invoke(() => _hotkeyService?.RegisterAll());
                };

                _logitechBrightnessKeys = new LogitechBrightnessKeys(Dispatcher);
                _logitechBrightnessKeys.BrightnessKeyPressed += increase =>
                {
                    if (!_cleanupStarted) _viewModel.StepMasterBrightness(increase);
                };
                _logitechBrightnessKeys.Initialize(handle, _viewModel.EnableLogitechBrightnessKeys);
                _viewModel.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(MainViewModel.EnableLogitechBrightnessKeys))
                    {
                        _logitechBrightnessKeys?.SetEnabled(_viewModel.EnableLogitechBrightnessKeys);
                    }
                };
            }
            catch (Exception ex)
            {
                App.Log($"[MainWindow] HwndSource hook error: {ex.Message}");
            }
        }

        public void UpdateDwmTheme(bool isLight)
        {
            try
            {
                var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                if (handle != IntPtr.Zero)
                {
                    int darkMode = isLight ? 0 : 1;
                    NativeMethods.DwmSetWindowAttribute(handle, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));
                    App.Log($"[MainWindow] Updated DWM theme: darkMode={darkMode}");
                }
                SetResourceReference(Window.BackgroundProperty, "ApplicationBackgroundBrush");
                SetResourceReference(Window.ForegroundProperty, "TextFillColorPrimaryBrush");
            }
            catch (Exception ex)
            {
                App.Log($"[MainWindow] DwmSetWindowAttribute error: {ex.Message}");
            }
        }

        public void UpdateTrayIcon()
        {
            try
            {
                if (_notifyIcon != null)
                {
                    var oldIcon = _currentTrayIcon;
                    _currentTrayIcon = IconHelper.CreateDynamicTrayIcon(_viewModel.IsLightTheme, _viewModel.IsSystemLightTheme);
                    _notifyIcon.Icon = _currentTrayIcon;
                    if (oldIcon != null)
                    {
                        NativeMethods.DestroyIcon(oldIcon.Handle);
                        oldIcon.Dispose();
                    }
                    App.LogDebug($"[MainWindow] Updated tray icon: isLightMode={_viewModel.IsLightTheme}, isTaskbarLight={_viewModel.IsSystemLightTheme}");
                }
            }
            catch (Exception ex)
            {
                App.Log($"[MainWindow] UpdateTrayIcon error: {ex.Message}");
            }
        }

        public void PrepareExplicitExit()
        {
            if (_cleanupStarted) return;
            _cleanupStarted = true;
            _isExplicitExit = true;
            try
            {
                if (_displayStateNotifyHandle != IntPtr.Zero)
                {
                    try { NativeMethods.UnregisterPowerSettingNotification(_displayStateNotifyHandle); } catch { }
                    _displayStateNotifyHandle = IntPtr.Zero;
                }
                _hotkeyService?.Dispose();
                _hotkeyService = null;
                _logitechBrightnessKeys?.Dispose();
                _logitechBrightnessKeys = null;
                _scrollHook?.Dispose();
                _clickTimer?.Stop();
                _osdWindow?.Close();
                _flyoutWindow?.Close();
                if (_notifyIcon != null)
                {
                    _notifyIcon.Visible = false;
                    _notifyIcon.Dispose();
                    _notifyIcon = null;
                }
                if (_currentTrayIcon != null)
                {
                    try { NativeMethods.DestroyIcon(_currentTrayIcon.Handle); } catch { }
                    try { _currentTrayIcon.Dispose(); } catch { }
                    _currentTrayIcon = null;
                }
                _viewModel?.Dispose();
            }
            catch (Exception ex)
            {
                App.Log($"[MainWindow] PrepareExplicitExit warning: {ex.Message}");
            }
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == App.WM_SHOWLUMINARK)
            {
                App.Log("[MainWindow] Received WM_SHOWLUMINARK broadcast! Bringing window to foreground.");
                ShowAndActivate();
                handled = true;
            }
            else if (msg == 0x0218) // WM_POWERBROADCAST
            {
                int powerEvent = wParam.ToInt32();
                if (powerEvent == NativeMethods.PBT_POWERSETTINGCHANGE && lParam != IntPtr.Zero)
                {
                    try
                    {
                        var setting = System.Runtime.InteropServices.Marshal.PtrToStructure<NativeMethods.POWERBROADCAST_SETTING>(lParam);
                        if (setting.PowerSetting == NativeMethods.GUID_CONSOLE_DISPLAY_STATE)
                        {
                            string stateStr = setting.Data switch { 0 => "Off (0)", 1 => "On (1)", 2 => "Dimmed (2)", _ => setting.Data.ToString() };
                            App.Log($"[Power] Console display state -> {stateStr}");
                            _viewModel.OnConsoleDisplayStateChanged(setting.Data);
                            // Keyboards often reconnect when the display wakes and drop HID++ diverts.
                            if (setting.Data == 1) _logitechBrightnessKeys?.RequestRearm();
                        }
                    }
                    catch { }
                }
                else
                {
                    App.Log($"[MainWindow] WM_POWERBROADCAST received (powerEvent=0x{powerEvent:X})");
                    if (powerEvent is 0x7 or 0x12) // PBT_APMRESUMESUSPEND, PBT_APMRESUMEAUTOMATIC
                    {
                        _logitechBrightnessKeys?.RequestRearm();
                    }
                }
                _viewModel.ReapplyAwakeState();
            }
            else if (msg == 0x007E) // WM_DISPLAYCHANGE
            {
                App.Log("[MainWindow] WM_DISPLAYCHANGE received");
                _viewModel.ScheduleDisplaySettingsRefresh(isDisplayEvent: true);
            }
            else if (msg == NativeMethods.WM_DEVICECHANGE)
            {
                if ((int)wParam == NativeMethods.DBT_DEVNODES_CHANGED)
                {
                    _viewModel.ScheduleDisplaySettingsRefresh(isDisplayEvent: false);
                }
            }
            else if (msg == WM_SYSCOMMAND && ((int)wParam & 0xFFF0) == SC_CLOSE)
            {
                _isSysCommandClose = true;
            }
            else if (msg == WM_QUERYENDSESSION)
            {
                App.Log($"[MainWindow] WM_QUERYENDSESSION received (lParam={lParam}) -> allowing shutdown");
                PrepareExplicitExit();
                handled = true;
                return (IntPtr)1; // Return TRUE to indicate willingness to shut down
            }
            else if (msg == WM_ENDSESSION)
            {
                App.Log($"[MainWindow] WM_ENDSESSION received (wParam={wParam})");
                PrepareExplicitExit();
                if (wParam != IntPtr.Zero)
                {
                    System.Windows.Application.Current.Shutdown();
                }
                handled = true;
                return IntPtr.Zero;
            }
            else if (msg == WM_CLOSE)
            {
                App.Log($"[MainWindow] WM_CLOSE received (isSysCommandClose={_isSysCommandClose}, explicitExit={_isExplicitExit})");
                if (!_isSysCommandClose && !_isExplicitExit)
                {
                    App.Log("[MainWindow] External/RestartManager WM_CLOSE detected -> triggering explicit exit");
                    PrepareExplicitExit();
                    Dispatcher.Invoke(() => System.Windows.Application.Current.Shutdown());
                    handled = true;
                    return IntPtr.Zero;
                }
            }
            else if (msg == LogitechBrightnessKeys.WM_INPUT)
            {
                // Leave handled=false so DefWindowProc cleans up the raw input buffer.
                _logitechBrightnessKeys?.HandleRawInput(lParam);
            }
            else if (msg == LogitechBrightnessKeys.WM_INPUT_DEVICE_CHANGE)
            {
                _logitechBrightnessKeys?.HandleDeviceChange(wParam);
            }
            else if (msg == NativeMethods.WM_HOTKEY)
            {
                int id = wParam.ToInt32();
                App.Log($"[MainWindow] WM_HOTKEY received: id={id}");
                if (_hotkeyService != null && _hotkeyService.HandleHotkeyMessage(id))
                {
                    handled = true;
                    return IntPtr.Zero;
                }
            }
            return IntPtr.Zero;
        }

        public void ShowAndActivate()
        {
            App.Log("[MainWindow] ShowAndActivate called");
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }
            Show();
            Visibility = Visibility.Visible;
            InvalidateVisual();
            Activate();
            Topmost = true;
            Topmost = false;
            Focus();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            App.Log($"[MainWindow] OnClosing called (explicitExit={_isExplicitExit}, isSysCommandClose={_isSysCommandClose}, minimizeToTray={_viewModel.MinimizeToTray})");
            if (!_isExplicitExit && _isSysCommandClose && _viewModel.MinimizeToTray)
            {
                e.Cancel = true;
                _isSysCommandClose = false;
                Hide();
                try
                {
                    _notifyIcon?.ShowBalloonTip(3000, "Luminark", "Luminark is running in the system tray. Click this icon anytime to open.", ToolTipIcon.Info);
                }
                catch { }
            }
            else
            {
                _isSysCommandClose = false;
                PrepareExplicitExit();
                base.OnClosing(e);
                System.Windows.Application.Current.Shutdown();
            }
        }

        private void OnThemeSwitchClicked(object sender, RoutedEventArgs e)
        {
            _viewModel.ToggleTheme();
        }

        private void OnQuickThemeToggleClicked(object sender, RoutedEventArgs e)
        {
            _viewModel.ToggleTheme();
        }

        private void OnRefreshDisplaysClicked(object sender, RoutedEventArgs e)
        {
            _ = _viewModel.RefreshMonitorsAsync(forceRecreate: true);
        }

        private void OnPresetClicked(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement element && element.Tag is string tagStr && uint.TryParse(tagStr, out uint val))
            {
                _viewModel.MasterBrightness = val;
            }
        }

        private void OnImportSunsetSunriseClicked(object sender, RoutedEventArgs e)
        {
            _viewModel.ImportSunsetSunriseTimes();
        }

        private void OnOpenGitHubClicked(object sender, RoutedEventArgs e)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://github.com/silviuk/Luminark")
                {
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                App.Log($"[MainWindow] Failed to open GitHub: {ex.Message}");
            }
        }

        private void OnShortcutTextBoxPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (sender is not System.Windows.Controls.TextBox textBox) return;

            var key = e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key;

            // Ignore pure modifier presses
            if (key is System.Windows.Input.Key.LeftCtrl or System.Windows.Input.Key.RightCtrl or
                       System.Windows.Input.Key.LeftAlt or System.Windows.Input.Key.RightAlt or
                       System.Windows.Input.Key.LeftShift or System.Windows.Input.Key.RightShift or
                       System.Windows.Input.Key.LWin or System.Windows.Input.Key.RWin)
            {
                return;
            }

            e.Handled = true;

            if (key is System.Windows.Input.Key.Back or System.Windows.Input.Key.Delete or System.Windows.Input.Key.Escape)
            {
                textBox.Text = "None";
                var be = textBox.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty);
                be?.UpdateSource();
                return;
            }

            var modifiers = System.Windows.Input.Keyboard.Modifiers;
            var parts = new List<string>();
            if (modifiers.HasFlag(System.Windows.Input.ModifierKeys.Control)) parts.Add("Ctrl");
            if (modifiers.HasFlag(System.Windows.Input.ModifierKeys.Alt)) parts.Add("Alt");
            if (modifiers.HasFlag(System.Windows.Input.ModifierKeys.Shift)) parts.Add("Shift");
            if (modifiers.HasFlag(System.Windows.Input.ModifierKeys.Windows) ||
                System.Windows.Input.Keyboard.IsKeyDown(System.Windows.Input.Key.LWin) ||
                System.Windows.Input.Keyboard.IsKeyDown(System.Windows.Input.Key.RWin)) parts.Add("Win");

            int virtualKey = System.Windows.Input.KeyInterop.VirtualKeyFromKey(key);

            if (parts.Count == 0)
            {
                // If no modifiers, allow dedicated special keys (VK_BRIGHTNESS_UP, VK_BRIGHTNESS_DOWN, F1-F24)
                if (virtualKey != 0xD8 && virtualKey != 0xD9 &&
                    !(virtualKey >= 0x70 && virtualKey <= 0x87))
                {
                    // Standard keys must have at least one modifier key
                    return;
                }
            }

            string keyName;
            if (virtualKey == 0xD8) keyName = "BrightnessUp";
            else if (virtualKey == 0xD9) keyName = "BrightnessDown";
            else
            {
                keyName = key.ToString();
                if (key >= System.Windows.Input.Key.D0 && key <= System.Windows.Input.Key.D9)
                {
                    keyName = keyName.Substring(1);
                }
            }

            parts.Add(keyName);
            string shortcut = string.Join("+", parts);

            textBox.Text = shortcut;
            var binding = textBox.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty);
            binding?.UpdateSource();
        }

        private void OnClearDarkShortcutClicked(object sender, RoutedEventArgs e)
        {
            _viewModel.DarkModeShortcut = "None";
        }

        private void OnClearLightShortcutClicked(object sender, RoutedEventArgs e)
        {
            _viewModel.LightModeShortcut = "None";
        }

        private void OnClearToggleShortcutClicked(object sender, RoutedEventArgs e)
        {
            _viewModel.ToggleThemeShortcut = "None";
        }

        private void OnClearLockShortcutClicked(object sender, RoutedEventArgs e)
        {
            _viewModel.LockAndTurnOffShortcut = "None";
        }

        private void OnClearBrightnessUpShortcutClicked(object sender, RoutedEventArgs e)
        {
            _viewModel.BrightnessUpShortcut = "None";
        }

        private void OnClearBrightnessDownShortcutClicked(object sender, RoutedEventArgs e)
        {
            _viewModel.BrightnessDownShortcut = "None";
        }

        private void OnResetShortcutsClicked(object sender, RoutedEventArgs e)
        {
            _viewModel.ResetShortcutsToDefaults();
        }

        private void OnResetMonitorNameClicked(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement el && el.Tag is Models.MonitorInfo monitor)
            {
                _viewModel.ResetMonitorName(monitor);
            }
        }

        private void OnResetInputNameClicked(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement el && el.Tag is Models.MonitorInputOption opt)
            {
                var monitor = System.Linq.Enumerable.FirstOrDefault(_viewModel.Monitors, m => m.AllInputOptions.Contains(opt));
                if (monitor != null)
                {
                    _viewModel.ResetInputName(monitor, opt);
                }
            }
        }

        private void OnRemoveInputOptionClicked(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement el && el.Tag is Models.MonitorInputOption opt)
            {
                var monitor = System.Linq.Enumerable.FirstOrDefault(_viewModel.Monitors, m => m.AllInputOptions.Contains(opt));
                if (monitor != null)
                {
                    _viewModel.RemoveInputOption(monitor, opt);
                }
            }
        }

        private void OnAddCustomInputClicked(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement btn && btn.Tag is Models.MonitorInfo monitor)
            {
                if (btn.Parent is System.Windows.Controls.Grid grid)
                {
                    var textboxes = grid.Children.OfType<System.Windows.Controls.TextBox>().ToList();
                    var codeBox = textboxes.FirstOrDefault();
                    var nameBox = textboxes.Skip(1).FirstOrDefault();
                    if (codeBox != null && !string.IsNullOrWhiteSpace(codeBox.Text))
                    {
                        string codeText = codeBox.Text.Trim();
                        if (codeText.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                        {
                            codeText = codeText.Substring(2);
                        }
                        if (uint.TryParse(codeText, System.Globalization.NumberStyles.HexNumber, null, out uint code) && code > 0)
                        {
                            string name = nameBox?.Text?.Trim() ?? "";
                            _viewModel.AddCustomInput(monitor, code, name);
                            codeBox.Text = "";
                            if (nameBox != null) nameBox.Text = "";
                        }
                    }
                }
            }
        }

    }
}
