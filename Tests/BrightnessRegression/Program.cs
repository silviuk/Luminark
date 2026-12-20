using System.Collections;
using System.Collections.ObjectModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using Lumina.Models;
using Lumina.Services;
using Lumina.ViewModels;

internal static class Program
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [STAThread]
    private static void Main(string[] args)
    {
        Lumina.App.SuppressLogging = true; // Fixtures must never write to the user's application log.
        try
        {
            if (args.Contains("--input-discovery"))
            {
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                var keyboards = new List<LogitechDevices.Keyboard>();
                LogitechDevices.Discover(keyboard =>
                {
                    Console.WriteLine($"{keyboard.Kind} keyboard at address {keyboard.Address} after {elapsed.ElapsedMilliseconds} ms");
                    keyboards.Add(keyboard);
                }, default).GetAwaiter().GetResult();
                Console.WriteLine($"Scan complete after {elapsed.ElapsedMilliseconds} ms");
                foreach (var keyboard in keyboards)
                {
                    using var stream = LogitechDevices.Connect(keyboard.Path);
                    LogitechKeys.Listen(stream, _ => { }, default, keyboard.Address, Console.WriteLine).GetAwaiter().GetResult();
                }
                using var night = new NightLightService(false);
                var info = night.GetNightLightInfo();
                Console.WriteLine($"Live state known: {info.HasLiveState}, active: {info.IsActive}, custom: {info.CustomHours}, start: {info.ScheduleStart}, end: {info.ScheduleEnd}, sunset: {info.Sunset}, sunrise: {info.Sunrise}");
                return;
            }
            if (args.Contains("--flyout-layout"))
            {
                CheckFlyoutLayout();
                return;
            }
            if (args.Contains("--read-displays"))
            {
                using var service = new MonitorService();
                foreach (var m in service.EnumerateMonitors())
                    Console.WriteLine($"{m.Type}: {m.CurrentBrightness}% ({m.MinBrightness}..{m.MaxBrightness}) handle={m.PhysicalHandle}");
                return;
            }
            if (args.Contains("--keyboard-startup"))
            {
                CheckKeyboardStartup();
                return;
            }
            if (args.Contains("--hardware-smoke") || args.Contains("--first-step"))
            {
                uint? restore = null;
                int option = Array.IndexOf(args, "--restore-brightness");
                if (option >= 0)
                {
                    if (option + 1 >= args.Length || !uint.TryParse(args[option + 1], out uint value) || value > 100)
                        throw new ArgumentException("Expected a restore brightness between 0 and 100.");
                    restore = value;
                }
                HardwareChecks.Run(restore, args.Contains("--first-step"));
            }
            else Run();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            Environment.ExitCode = 1;
        }
        finally { Application.Current?.Shutdown(); }
    }

    private static void Run()
    {
        _ = new Application();
        using (var service = new MonitorService())
        {
            var handles = (Dictionary<string, IntPtr>)typeof(MonitorService).GetField("_physicalHandles", Private)!.GetValue(service)!;
            var monitor = new MonitorInfo { Id = "LG", Type = MonitorType.DdcCi };
            var resolve = typeof(MonitorService).GetMethod("ResolveHandle", Private)!;
            Assert(!(bool)resolve.Invoke(service, [monitor])!, "Missing display must be rejected");
            handles[monitor.Id] = IntPtr.Zero;
            Assert((bool)resolve.Invoke(service, [monitor])!, "DXVA2 handle zero must be accepted");
        }
        var countdown = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        Set(countdown, "_settings", new AppSettings { LockScreenDelaySeconds = 1 });
        try
        {
            countdown.StartLockAndTurnOff();
            Assert(countdown.IsLockingCountdown && countdown.LockCountdownRemaining == 1,
                "One-second countdown did not start");
        }
        finally { countdown.CancelLockCountdown(); }
        Assert(!countdown.IsLockingCountdown, "Countdown did not cancel");
        CheckPlacement();
        CheckHardwareBurst(linked: true);
        CheckHardwareBurst(linked: false);
        CheckHardwareBurst(linked: true, enabled: false);
        CheckRapidDebounce();
        ReliabilityChecks.Run();
        ThemeChecks.Run();
        InputChecks.Run();
        Console.WriteLine("PASS: rapid hardware events, linked/independent/disabled sync, user edits, debounce cancellation");
    }

    private static void CheckPlacement()
    {
        var area = new System.Drawing.Rectangle(-2560, -200, 2560, 1400);
        var icon = new System.Drawing.Rectangle(-210, 1200, 32, 32);
        Assert(TrayPlacement.Matches(icon, new(-200, 1210)) && !TrayPlacement.Matches(icon, new(1800, 1020)),
            "Shell icon must match the click");
        var size = new System.Drawing.Size(540, 750);
        var bottom = TrayPlacement.Place(area, icon, size, 1.5);
        Assert(bottom.Y == 438 && bottom.X == -552, "Negative-origin 150% display");
        Assert(TrayPlacement.Place(area, new(-900, -245, 40, 40), size, 1.5).Y == -188, "Top taskbar");
        Assert(TrayPlacement.Place(area, new(0, 400, 40, 40), size, 1.5).X == -552, "Right taskbar");
        Assert(TrayPlacement.Place(area, new(-2600, 400, 40, 40), size, 1.5).X == -2548, "Left taskbar");
        Assert(TrayPlacement.Place(area, new(-900, 1180, 1, 1), size, 1.5).Y == 418, "Auto-hide click");
        Assert(TrayPlacement.Place(area, new(-900, 1000, 32, 32), size, 1.5).Y == 238, "Overflow panel");
        Console.WriteLine("PASS: tray click validation, all edges, auto-hide, overflow and 150% negative origin");
    }

    private static void CheckFlyoutLayout()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ThemesDictionary());
        app.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ControlsDictionary());
        var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        var settings = new AppSettings { IsMonitorsLinked = true, SyncWithNightLight = false };
        Set(vm, "_settings", settings);
        var monitors = new ObservableCollection<MonitorInfo>();
        Set(vm, "<Monitors>k__BackingField", monitors);
        monitors.Add(new MonitorInfo { Id = "single", FriendlyName = "Display 1" });
        var window = new Lumina.TrayFlyoutWindow(vm, null!, () => { }) { ShowActivated = false, Opacity = 0 };
        window.SetAnchorPoint(new System.Drawing.Point(100, (int)SystemParameters.WorkArea.Bottom - 1));
        void Layout()
        {
            window.UpdateLayout();
            app.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Console.WriteLine($"Flyout height {window.ActualHeight:F1}, bottom {window.Top + window.ActualHeight:F1}, scroll range {window.FlyoutScroll.ScrollableHeight:F1}");
        }
        try
        {
            window.Show();
            Layout();
            double linked = window.ActualHeight;
            double bottom = window.Top + linked;
            settings.IsMonitorsLinked = false;
            Call(vm, "OnPropertyChanged", nameof(MainViewModel.IsMonitorsLinked));
            Layout();
            Assert(window.ActualHeight > linked, "Unlinking did not expand the flyout");
            Assert(Math.Abs(window.Top + window.ActualHeight - bottom) < 2, "Flyout lost its bottom anchor");
            var card = (System.Windows.Controls.ContentPresenter)window.MonitorCards.ItemContainerGenerator.ContainerFromIndex(0);
            var toggle = (System.Windows.Controls.Primitives.ToggleButton)window.MonitorCards.ItemTemplate.FindName("ExpandCard", card);
            double expanded = window.ActualHeight;
            toggle.IsChecked = false;
            Layout();
            Assert(window.ActualHeight < expanded, "Monitor card did not collapse");
            toggle.IsChecked = true;
            Layout();
            Assert(Math.Abs(window.ActualHeight - expanded) < 2, "Monitor controls did not return");
            for (int i = 2; i <= 80; i++) monitors.Add(new MonitorInfo { Id = i.ToString(), FriendlyName = $"Display {i}" });
            Layout();
            Assert(window.ActualHeight <= window.MaxHeight + 1 && window.FlyoutScroll.ScrollableHeight > 0, "Flyout overflow was not scrollable");
            var sliderPosition = window.MasterSlider.TranslatePoint(new Point(), window);
            var wheel = new System.Windows.Input.MouseWheelEventArgs(
                System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, -120)
            {
                RoutedEvent = System.Windows.Input.Mouse.PreviewMouseWheelEvent
            };
            window.FlyoutScroll.RaiseEvent(wheel);
            Assert(!wheel.Handled, "Brightness shortcut intercepted scrolling");
            wheel.RoutedEvent = System.Windows.Input.Mouse.MouseWheelEvent;
            window.FlyoutScroll.RaiseEvent(wheel);
            Layout();
            Assert(sliderPosition == window.MasterSlider.TranslatePoint(new Point(), window), "Master slider moved during scroll");
            Assert(window.FlyoutScroll.VerticalOffset > 0, "Flyout did not scroll");
            settings.IsMonitorsLinked = true;
            Call(vm, "OnPropertyChanged", nameof(MainViewModel.IsMonitorsLinked));
            Layout();
            Assert(Math.Abs(window.ActualHeight - linked) < 2, "Relinking did not shrink the flyout");
            Console.WriteLine("PASS: flyout expansion, anchoring, scrolling and collapse");
        }
        finally { window.Close(); }
    }

    private static void CheckKeyboardStartup()
    {
        if (NativeMethods.IsWorkstationLocked()) throw new InvalidOperationException("Workstation locked");
        using var service = new MonitorService();
        var initial = service.EnumerateMonitors();
        var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        Set(vm, "_monitorService", service);
        Set(vm, "_consoleDisplayState", (byte)1);
        Set(vm, "_settings", new AppSettings
        {
            LogitechKeysEnabled = true, BrightnessStep = 1,
            KnownExternalMonitorIds = initial.Select(m => m.Id).ToList()
        });
        Set(vm, "<Monitors>k__BackingField", new ObservableCollection<MonitorInfo>());
        vm.ApplyDetectedMonitors(initial);
        var external = vm.Monitors.First(m => m.Type == MonitorType.DdcCi && m.IsActive);
        uint original = HardwareChecks.ReadBrightness(external);
        var initialHandle = external.PhysicalHandle;
        vm.PrepareBrightnessKeysAsync().GetAwaiter().GetResult();
        Assert(external.IsActive && external.PhysicalHandle == initialHandle, "Startup discarded a detected display");
        Console.WriteLine("PASS: startup retained the detected external monitor");
        Console.WriteLine($"Startup handle={initialHandle}, active displays={vm.Monitors.Count(m => m.IsActive)}");
        if (Environment.GetCommandLineArgs().Contains("--repeat-scan"))
        {
            vm.RefreshMonitors(forceRecreate: true);
            external = vm.Monitors.Single(m => m.Id == external.Id && m.IsActive);
            Assert(external.MaxBrightness > 0, "Lost external brightness limits on second scan");
            Console.WriteLine("PASS: external monitor survived second scan");
        }
        // Exercise the real key step on just this monitor, leaving other displays alone.
        foreach (var other in vm.Monitors.Where(m => m != external)) other.IsActive = false;
        Set(vm, "_masterBrightness", original);
        uint target = original < external.MaxBrightness ? original + 1 : original - 1;
        try
        {
            vm.StepMasterBrightness(target > original);
            service.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
            Assert(vm.MasterBrightness == target && HardwareChecks.ReadBrightness(external) == target,
                "Indicator and external display disagree after startup");
            Console.WriteLine($"PASS: first keyboard step {original}% to {target}%");
        }
        finally
        {
            service.SetBrightness(external, original);
            service.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
            Assert(HardwareChecks.ReadBrightness(external) == original, "Brightness restore failed");
            Console.WriteLine($"PASS: restored {original}%");
        }
    }

    private static void CheckHardwareBurst(bool linked, bool enabled = true)
    {
        using var service = new MonitorService();
        // Bypass startup (monitor discovery, power settings, registry and WMI).
        // Exercise the real property subscriptions and event handler on the WPF dispatcher.
        var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        Set(vm, "_monitorService", service);
        Set(vm, "_settings", new AppSettings { IsMonitorsLinked = linked, SyncLaptopBrightnessKeys = enabled });
        var monitor = new MonitorInfo { Id = "test", Type = MonitorType.WmiInternal, CurrentBrightness = 10 };
        Set(vm, "<Monitors>k__BackingField", new ObservableCollection<MonitorInfo> { monitor });
        Call(vm, "SetupMonitorEventsAndSettings", monitor, 1);
        var observed = new List<uint>();
        vm.BrightnessStepped += observed.Add;

        foreach (uint brightness in new uint[] { 20, 30, 40, 50, 60 })
            Call(vm, "OnInternalBrightnessChanged", null, brightness);
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

        // Inspect before the debounce delay expires; no hardware writes should exist.
        var writes = (IDictionary)typeof(MonitorService).GetField("_workers", Private)!.GetValue(service)!;
        Assert(writes.Count == 0, "A hardware observation scheduled a write back to the laptop");
        Assert(monitor.CurrentBrightness == (enabled ? 60u : 10u), "Final hardware value was lost");
        Assert(observed.Count == (enabled ? 5 : 0), "Rapid hardware events were suppressed");
        if (enabled && linked) Assert(vm.MasterBrightness == 60, "Linked master brightness did not reach final value");

        // A real user edit must still reach SetBrightness. Unknown avoids native hardware calls.
        monitor.Type = MonitorType.Unknown;
        monitor.CurrentBrightness = 75;
        Assert(writes.Contains(monitor.Id), "Individual user edits no longer schedule brightness writes");
    }

    private static void CheckRapidDebounce()
    {
        using var service = new MonitorService();
        var monitor = new MonitorInfo { Id = "debounce-test", Type = MonitorType.Unknown };
        for (int i = 0; i < 2000; i++) service.SetBrightness(monitor, (uint)(i % 101));
        Thread.Sleep(150);
        Assert(monitor.CurrentBrightness == 1999 % 101, "Rapid writes lost the latest target");
    }

    private static void Set(object target, string field, object value) =>
        target.GetType().GetField(field, Private)!.SetValue(target, value);

    private static void Call(object target, string method, params object?[] args) =>
        target.GetType().GetMethod(method, Private)!.Invoke(target, args);

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
