using System;
using System.Windows;
using System.Windows.Media;
using Lumina.Services;
using Lumina.ViewModels;

namespace Lumina
{
    public partial class TrayFlyoutWindow : Window
    {
        private readonly MainViewModel _viewModel;
        private readonly TrayScrollHook _scrollHook;
        private readonly Action _openDashboardCallback;

        internal TrayFlyoutWindow(MainViewModel viewModel, TrayScrollHook scrollHook, Action openDashboardCallback)
        {
            InitializeComponent();
            _viewModel = viewModel;
            _scrollHook = scrollHook;
            _openDashboardCallback = openDashboardCallback;
            DataContext = _viewModel;

            Deactivated += (s, e) =>
            {
                if (IsVisible)
                {
                    Hide();
                    _viewModel.CancelLockCountdown();
                }
            };

            PreviewKeyDown += (s, e) =>
            {
                if (e.Key == System.Windows.Input.Key.Enter && _viewModel.HasActiveInputSwitch)
                {
                    var switching = System.Linq.Enumerable.FirstOrDefault(_viewModel.Monitors, m => m.IsSwitchingInput);
                    if (switching != null)
                    {
                        switching.ExecuteInputSwitchNow();
                        e.Handled = true;
                        return;
                    }
                }
                if (e.Key == System.Windows.Input.Key.Escape)
                {
                    if (_viewModel.HasActiveInputSwitch)
                    {
                        _viewModel.CancelAllInputSwitches();
                        e.Handled = true;
                        return;
                    }
                    if (_viewModel.IsLockingCountdown)
                    {
                        _viewModel.CancelLockCountdown();
                        e.Handled = true;
                        return;
                    }
                    Hide();
                    _viewModel.CancelLockCountdown();
                    e.Handled = true;
                }
            };

            DpiChanged += (_, _) => QueueReposition();
            SizeChanged += (_, _) => QueueReposition();

            PreviewMouseWheel += (s, e) =>
            {
                // Let the viewer handle wheel input whenever some controls are off-screen.
                if (FlyoutScroll.IsVisible && FlyoutScroll.ScrollableHeight > 0) return;
                int step = e.Delta > 0 ? 5 : -5;
                long newBright = (long)_viewModel.MasterBrightness + step;
                _viewModel.MasterBrightness = (uint)Math.Clamp(newBright, 0, 100);
                e.Handled = true;
            };
        }

        private System.Drawing.Point? _lastAnchorPoint;
        private bool _repositionPending;
        private NativeMethods.Rect? _openingIconRect;

        private void QueueReposition()
        {
            if (_repositionPending || !IsVisible) return;
            _repositionPending = true;
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
            {
                _repositionPending = false;
                if (IsVisible) UpdatePosition(_lastAnchorPoint);
            });
        }

        public void SetAnchorPoint(System.Drawing.Point pt)
        {
            _lastAnchorPoint = pt;
        }

        public void ShowNearTray(System.Drawing.Point? anchorPoint = null)
        {
            _lastAnchorPoint = anchorPoint;
            _openingIconRect = ReadIconRect(anchorPoint);
            new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle();
            FlyoutScroll.ScrollToTop();
            UpdatePosition(_lastAnchorPoint);
            UpdateDwmTheme();
            Show();
            Activate();
            Focus();

            QueueReposition();
            _ = _viewModel.RefreshCurrentInputsAsync();
        }

        private void UpdateDwmTheme()
        {
            try
            {
                var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                if (handle != IntPtr.Zero)
                {
                    int darkMode = _viewModel.IsLightTheme ? 0 : 1;
                    NativeMethods.DwmSetWindowAttribute(handle, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));
                }
            }
            catch { }
        }

        public void ToggleVisibility(System.Drawing.Point? anchorPoint = null)
        {
            if (IsVisible)
            {
                Hide();
                _viewModel.CancelLockCountdown();
            }
            else
            {
                ShowNearTray(anchorPoint);
            }
        }

        private NativeMethods.Rect? ReadIconRect(System.Drawing.Point? click)
        {
            if (!_scrollHook.TryGetTrayIconRect(out var r)) return null;
            var bounds = System.Drawing.Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            if (!TrayPlacement.Matches(bounds, click)) return null;
            var center = new System.Drawing.Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
            return System.Windows.Forms.Screen.FromPoint(center).Bounds.Contains(center) ? r : null;
        }

        internal void RefreshTrayAnchor()
        {
            _openingIconRect = ReadIconRect(null);
            if (_openingIconRect == null && _lastAnchorPoint is { } old &&
                !System.Windows.Forms.Screen.FromPoint(old).Bounds.Contains(old))
                _lastAnchorPoint = null;
            QueueReposition();
        }

        private void UpdatePosition(System.Drawing.Point? fallbackPoint = null)
        {
            try
            {
                var point = fallbackPoint ?? System.Windows.Forms.Cursor.Position;
                var anchor = _openingIconRect is { } rect
                    ? System.Drawing.Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom)
                    : new System.Drawing.Rectangle(point.X, point.Y, 1, 1);
                var targetPoint = new System.Drawing.Point(anchor.Left + anchor.Width / 2, anchor.Top + anchor.Height / 2);
                var targetScreen = System.Windows.Forms.Screen.FromPoint(targetPoint);
                var workArea = targetScreen.WorkingArea;

                // 3. Obtain monitor DPI scale
                double dpiScaleX = 1.0;
                double dpiScaleY = 1.0;
                try
                {
                    var pt = new NativeMethods.POINT { x = targetPoint.X, y = targetPoint.Y };
                    IntPtr hMonitor = NativeMethods.MonitorFromPoint(pt, NativeMethods.MONITOR_DEFAULTTONEAREST);
                    if (hMonitor != IntPtr.Zero && NativeMethods.GetDpiForMonitor(hMonitor, 0, out uint dpiX, out uint dpiY) == 0 && dpiX > 0 && dpiY > 0)
                    {
                        dpiScaleX = dpiX / 96.0;
                        dpiScaleY = dpiY / 96.0;
                    }
                    else
                    {
                        var dpi = VisualTreeHelper.GetDpi(this);
                        dpiScaleX = dpi.DpiScaleX;
                        dpiScaleY = dpi.DpiScaleY;
                    }
                }
                catch
                {
                    var dpi = VisualTreeHelper.GetDpi(this);
                    dpiScaleX = dpi.DpiScaleX;
                    dpiScaleY = dpi.DpiScaleY;
                }

                if (dpiScaleX <= 0) dpiScaleX = 1.0;
                if (dpiScaleY <= 0) dpiScaleY = 1.0;

                // 4. Measure layout size in DIPs and enforce MaxHeight
                double maxAllowedDipHeight = Math.Max(1, (workArea.Height / dpiScaleY) - 20);
                MaxHeight = maxAllowedDipHeight;

                double windowWidth = Width;
                double windowHeight = IsVisible && ActualHeight > 0 ? ActualHeight : 460;
                windowHeight = Math.Min(windowHeight, maxAllowedDipHeight);

                double physWidth = windowWidth * dpiScaleX;
                double physHeight = windowHeight * dpiScaleY;

                var location = TrayPlacement.Place(workArea, anchor, new System.Drawing.Size(
                    (int)Math.Ceiling(physWidth), (int)Math.Ceiling(physHeight)), dpiScaleX);
                var hwnd = new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle();
                NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST,
                    location.X, location.Y, 0, 0, NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOSIZE);
                App.LogDebug($"[TrayFlyout] {targetScreen.DeviceName} anchor={anchor}, position={location}, dpi={dpiScaleX:F2}");
            }
            catch (Exception ex)
            {
                App.Log($"[TrayFlyout] UpdatePosition error: {ex.Message}");
            }
        }

        private void OnRefreshDisplaysClicked(object sender, RoutedEventArgs e)
        {
            _ = _viewModel.RefreshMonitorsAsync(forceRecreate: true);
        }

        private void OnToggleThemeClicked(object sender, RoutedEventArgs e)
        {
            _viewModel.ToggleTheme();
        }

        private void OnOpenFullDashboardClicked(object sender, RoutedEventArgs e)
        {
            Hide();
            _openDashboardCallback();
        }

        private void OnMonitorListVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (!FlyoutScroll.IsVisible || !SystemParameters.ClientAreaAnimation) return;
            var slide = new TranslateTransform();
            FlyoutScroll.RenderTransform = slide;
            var duration = TimeSpan.FromMilliseconds(150);
            slide.BeginAnimation(TranslateTransform.YProperty,
                new System.Windows.Media.Animation.DoubleAnimation(8, 0, duration));
            FlyoutScroll.BeginAnimation(OpacityProperty,
                new System.Windows.Media.Animation.DoubleAnimation(0, 1, duration));
        }

        private void OnToggleLinkMonitorsClicked(object sender, RoutedEventArgs e)
        {
            _viewModel.ToggleMonitorsLinked();
        }

        private void OnLockAndTurnOffClicked(object sender, RoutedEventArgs e)
        {
            if (_viewModel.IsLockingCountdown)
            {
                _viewModel.CancelLockCountdown();
            }
            else
            {
                _viewModel.StartLockAndTurnOff();
            }
        }

        private void OnPresetClicked(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement el && el.Tag is string tagStr && uint.TryParse(tagStr, out uint val))
            {
                _viewModel.MasterBrightness = val;
            }
        }

        private void OnToggleMonitorMuteClicked(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement el && el.Tag is Lumina.Models.MonitorInfo monitor)
            {
                monitor.ToggleMute();
            }
        }

        private void OnCancelInputSwitchClicked(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement el && el.Tag is Lumina.Models.MonitorInfo monitor)
            {
                monitor.CancelInputSwitch();
            }
            else
            {
                _viewModel.CancelAllInputSwitches();
            }
        }

        private void OnExecuteInputSwitchNowClicked(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement el && el.Tag is Lumina.Models.MonitorInfo monitor)
            {
                monitor.ExecuteInputSwitchNow();
            }
        }
    }
}
