# Changelog

All notable changes to Luminark are documented in this file.
The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.2.0] - 2026-12-20

- Navigate the new sidebar to find automation, display, shortcut and power settings.
- Adjust brightness, speaker volume and video input from each supported display’s dashboard card. Expand Configure inputs to rename ports.
- Unlink monitors in Quick Controls to use collapsible display cards. The list scrolls while master brightness stays in place.
- Keep Quick Controls near the tray icon when changing display scale, expanding cards or using the hidden icon menu.
- Use brightness keys on compatible Logitech keyboards over Bluetooth, Unifying or Logi Bolt. Enable them under Displays.
- Follow manual Windows Night Light changes and see the next scheduled transition on the dashboard.
- Fix external brightness control on first launch, exclude inactive laptop panels and restore monitor volume after unmuting.
- Choose a one-second Lock & Screen Off delay under Power. The default remains three seconds.
- New profiles follow Night Light, start in the tray at sign-in and open the main window on double-click. Existing preferences are preserved.

## [1.1.23] - 2026-10-25

### Fixed
- Refresh every primary and secondary taskbar after changing the Windows theme, including explicit shell theme-resource invalidation.
- Serialize and coalesce shell refreshes so rapid theme changes cannot start overlapping broadcasts.
- Read the latest theme when queued preference callbacks run; coalesce duplicate callbacks and ignore pending work after shutdown.
- Add regression coverage for stale theme callbacks, rapid switches, multiple secondary taskbars and disposal.

## [1.1.22] - 2026-10-25

### Fixed
- Make the Windows installer build use the globally installed .NET runtime, matching the installer's prerequisite check. A DOTNET_ROOT or DOTNET_ROOT_X64 override pointing to an older private runtime no longer causes a false missing-.NET-10 launch error.
- Verify fresh application startup with conflicting private-runtime overrides during installer acceptance testing.

## [1.1.21] - 2026-10-24

### Fixed
- Keep registry watcher keys open until notifications complete; cancel and join watcher threads on shutdown.
- Share current settings between the scheduler and UI, validate deserialized configuration, and save atomically with a recovery backup.
- Bound and serialize brightness/volume commands, prevent stale monitor scans from undoing newer input, and safely own/release native monitor handles.
- Drain hardware work before cleanup, stop input/OSD timers, and make service disposal idempotent.
- Fix stale client pixels when first restoring the tray-started window on .NET 10.
- Repair the runtime bootstrapper's checksum argument and validate the Microsoft publisher before runtime installation.

### Performance
- Remove forced GC/finalizer waits/working-set eviction from startup, show/hide, and periodic idle paths.
- Use bounded background logging and coalesced tray-scroll delivery.
- Add read-only performance sampling and regression tests for idle notifications, scheduling, persistence, shutdown, and bounded queues.

### Security and Maintenance
- Migrate to .NET 10 LTS and current System.Management; pin SDK, NuGet dependencies, workflow actions, runtime downloads, and release tooling.
- Support optional trusted publisher signing with fail-closed certificate and timestamp verification when enabled. This release is unsigned while signing enrollment is deferred.
- Add dependency audits and Dependabot updates. Keep Store and WinGet publication disabled by default pending explicit approval.

## [1.1.20] - 2026-10-24

### Fixed
- Fixed rapid hardware brightness key presses being ignored and reflected only on a later press, including Logitech keyboard controls.
- Prevented hardware brightness observations from writing back to the laptop, eliminating the feedback loop and the 1.2-second event suppression window.
- Fixed a disposed cancellation-token source race that could drop monitor brightness updates.
- Added regression coverage for rapid hardware events, linked and independent monitors, disabled sync, individual edits, and rapid cancellation.

## [1.1.19] - 2026-10-18

### Added & Enhanced
- **Global Brightness Hotkeys for External Keyboards (Logitech MX Keys, etc.)**:
  - Added configurable global shortcuts for **Increase Master Brightness** (default `Ctrl+Alt+Up`) and **Decrease Master Brightness** (default `Ctrl+Alt+Down`).
  - Added configurable step size ($1\%$, $2\%$, $5\%$, $10\%$) in Settings to control how much brightness changes per keypress.
  - Native support for consumer media / brightness virtual keys (`VK_BRIGHTNESS_UP` `0xD8` and `VK_BRIGHTNESS_DOWN` `0xD9`), function keys (`F1`–`F24`), and directional arrows.
  - Omitted `MOD_NOREPEAT` on brightness hotkeys so holding down the key smoothly steps the master brightness across all linked monitors.
- **Laptop Hardware Fn Brightness Key Synchronization**:
  - Added real-time WMI event watcher listening to `root\wmi:WmiMonitorBrightnessEvent`.
  - When pressing native laptop Fn brightness keys, Luminark captures the hardware brightness change and immediately mirrors it across all linked external (DDC/CI) monitors in real time.
  - Includes a 1.2-second loop-prevention filter so Luminark's own WMI adjustments do not echo back.
- **Modern Windows 11 On-Screen Display (OSD) Overlay**:
  - Added a non-activating, lightweight, Fluent-styled on-screen display flyout (`BrightnessOsdWindow`) that floats above games and apps without stealing input focus.
  - Displays dynamic sun/brightness icon, smooth progress bar, and percentage readout for 1.3s with fade-in/fade-out animations upon hotkey trigger or tray scroll.
  - Can be toggled on or off in Settings.

## [1.1.18] - 2026-10-12

### Fixed
- **External USB-C / 4K Monitor Wake & Recovery After "Lock & Screen Off"**:
  - **Eliminated DDC/CI `0xD6 = 0x04` (Soft Power Off) Controller Lockups**: Removed post-lock DDC/CI `VCP 0xD6 = 0x04` (Hard/Soft Power Off) waves that caused external USB-C / DisplayPort monitors (such as 42-inch LG 4K displays) to shut down their internal scaler / USB-C PD controller or wedge mid-link teardown, previously requiring an AC mains power cycle to recover. External displays now transition cleanly into native hardware standby when Windows drops the video signal and wake automatically when video output resumes.
  - **Immediate Lock Display Timeout Restoration on Screen Off**: Hooked `GUID_CONSOLE_DISPLAY_STATE` (`Off = 0`) to cancel remaining post-lock power-off waves and automatically restore `VIDEOCONLOCK` (`60s`) and `VIDEOIDLE` (`300s`/`180s`) 2 seconds after displays power down (with a 10-second fallback), rather than holding `1s` timeouts until `SessionUnlock`. This prevents Windows from cutting the USB-C DisplayPort video signal 1 second into a monitor's wake/link-training sequence while on the lock screen.
  - **Self-Healing Workstation Lock State Synchronization**: Synchronized `_isWorkstationLocked` against `NativeMethods.IsWorkstationLocked()` on display wake, display change refreshes, and keep-awake heartbeats so Windows Automatic Restart Sign-On (ARSO) startups never leave the app stuck in locked state.

## [1.1.17] - 2026-10-11

### Fixed & Enhanced
- **Reliable "Lock & Screen Off" Across Internal Laptop Displays & External Monitors**:
  - **Fixed Per-Thread `ES_DISPLAY_REQUIRED` Kernel Hold Leak**: Resolved a critical Win32 threading issue where the background 30-second keep-awake timer (`_backgroundHeartbeatTimer`) invoked `SetThreadExecutionState(ES_CONTINUOUS | ES_DISPLAY_REQUIRED)` on random `.NET ThreadPool` worker threads. Because `SetThreadExecutionState` is tracked per-thread in the Windows kernel, clearing `ES_DISPLAY_REQUIRED` on the UI thread when locking left orphaned display-required holds on ThreadPool threads that permanently blocked Windows from powering off screens. All `SetThreadExecutionState` calls are now strictly marshaled onto the main UI thread.
  - **Eliminated Premature 5-Second `VIDEOCONLOCK` Reset**: Removed the 5-second timer that restored `VIDEOCONLOCK` back to 60s before Windows 11 `LogonUI.exe` and Windows Hello finished their ~6–8 second lock screen transition. Both `VIDEOCONLOCK` and `VIDEOIDLE` are now held at 1s for the duration of the lock session (even when "Turn off display" is set to "Never") and cleanly restored to their original AC/DC values upon `SessionUnlock`, application exit, or startup recovery.
  - **Post-Lock Multi-Wave Display Power-Down**: Moved external DDC/CI monitor standby commands (`VCP 0xD6 = 0x02` Standby + `0x04` Off with automatic physical handle re-acquisition) and desktop `SC_MONITORPOWER(2)` broadcasts into cancellable post-lock waves (`1.2s`, `4.0s`, and `9.5s` after `LockWorkStation()`), ensuring `LogonUI.exe` desktop switching does not immediately wake external monitors back up.
  - **Suppressed Background Monitor Probing While Locked**: Deferred `WM_DISPLAYCHANGE` and `WM_DEVICECHANGE` (`DBT_DEVNODES_CHANGED`) I2C hardware scans while the workstation is locked so background device events never wake sleeping monitors.

## [1.1.16] - 2026-09-29

### Fixed & Enhanced
- **Mouse Responsiveness & Jitter Elimination**:
  - **Thread-Isolated Low-Level Mouse Hook (`TrayScrollHook`)**: Moved the global low-level mouse hook (`WH_MOUSE_LL`) off the main WPF UI thread and onto a dedicated, high-priority background STA worker thread with its own lightweight Win32 message loop. The hook procedure now returns in nanoseconds and dispatches scroll actions asynchronously, completely preventing UI freezes, DDC/CI communications, or garbage collection from delaying OS mouse input.
  - **Offloaded Monitor Enumeration & Hardware I2C Queries**: Converted multi-stage display change detection (`DBT_DEVNODES_CHANGED`) and monitor redetection to run asynchronously in background tasks. DDC/CI VCP queries and MCCS capabilities string reads over physical I2C buses no longer block the UI message loop.
  - **Eliminated Synthetic Mouse Nudges**: Completely removed synthetic `mouse_event(MOUSEEVENTF_MOVE, 0, 0, 0)` keep-awake calls from `ReapplyAwakeState`, preventing zero-delta input packet injection from interfering with physical mouse movement and high-polling-rate gaming mice.
  - **Tray Scroll Wheel Toggle Setting**: Added a user setting and dashboard toggle switch under Settings ("Mouse Wheel Scroll on Tray Icon") to allow enabling or disabling tray scroll brightness adjustment on demand.

## [1.1.15] - 2026-09-28

### Fixed & Optimized
- **Aggressive Runtime Memory Optimization & Working Set Reduction**:
  - **Re-engineered Memory Trimming**: Re-implemented comprehensive working set trimming in `MainWindow.TrimMemory()` utilizing full Gen2 garbage collection, finalizer draining, Large Object Heap (LOH) compaction, and Win32 `EmptyWorkingSet` + `SetProcessWorkingSetSize`. This aggressively sheds resident cold pages, DirectX/Direct3D render buffers, and JIT-compiled assemblies down to a minimal ~15–30 MB working set when idle in the tray.
  - **Shed Startup JIT & XAML Memory**: Added a 3-second post-startup stabilization task that automatically purges transient initialization buffers, monitor enumeration structures, and XAML parser artifacts after the application completes startup minimized to the tray.
  - **Periodic Idle Memory Maintenance**: Added a periodic background memory maintenance check in `ScheduleService` (every ~10 minutes) that runs only when all application windows are hidden/minimized, permanently preventing memory ballooning or creep over multi-day runtimes.
  - **Enabled .NET 8 Dynamic Adaptation to Application Sizes (DATAS)**: Configured `GarbageCollectionAdaptationMode=1` in the project runtime settings, enabling .NET 8 DATAS GC to dynamically shrink GC heap size and boundaries according to actual live demand for desktop utility processes.

## [1.1.14] - 2026-09-28

### Fixed & Enhanced
- **Monitor Input Selection & Detection**:
  - **Fixed Phantom & Inaccurate Input Lists**: Stopped unconditionally populating all 7 standard inputs on every monitor. Now queries and respects the monitor's physical DDC/CI MCCS capabilities string (`VCP 0x60`), displaying only the genuine video ports physically supported by the display.
  - **Robust Capabilities Parsing**: Enhanced MCCS capabilities string parser to support whitespace, name-value pairs, and hex representations across monitor manufacturers (LG, Dell, Samsung, ASUS, etc.).
  - **Fixed Input Switching Cancellation on Flyout Deactivation**: Resolved a critical bug where losing focus or closing the quick controls tray flyout immediately triggered `Deactivated` and cancelled active input switch countdowns. Flyout dismissal now allows selected input switches to complete normally.
  - **Immediate Switch Execution ("Switch Now")**: Added a "Switch Now" button to the input switch countdown banner in the tray flyout and bound the `Enter` key to trigger immediate execution without waiting for the countdown timer.
  - **Resilient Win32 DDC/CI Input Switching**: Added physical monitor handle reacquisition fallback, retry mechanisms, and high-byte preservation to `SetInputSource`, ensuring commands succeed even if the display handle was invalidated or the bus was busy.
  - **Asynchronous Live Input Polling**: Asynchronously refreshes the active input source when the quick controls flyout opens, keeping input checkmarks up to date if inputs were switched via the monitor's physical OSD buttons.
  - **Custom Port Code & Input Management**: Added custom port addition (code + custom name) and input removal directly from the Main Dashboard settings.

## [1.1.13] - 2026-09-28

### Fixed & Optimized
- **Memory Utilization & Leak Fixes**:
  - Eliminated the artificial working set ballooning caused by `EmptyWorkingSet()` and forced Gen2 GC cycles, replacing it with natural and efficient runtime memory management.
  - Resolved an unmanaged handle and background thread leak in `SettingsService.Load()` where a `NightLightService` instance was created without being disposed on fresh installations.
  - Fixed WMI COM object leaks by ensuring all `ManagementObject` instances returned from `ManagementObjectSearcher` queries are disposed deterministically.
  - Implemented `IDisposable` in `ThemeService` to clean up static `SystemEvents.UserPreferenceChanged` event registrations on application exit.
  - Ensured native Win32 GDI icon handles (`HICON`) are cleanly destroyed via `DestroyIcon` upon explicit exit.
  - Tracked and unregistered the thread pool single-instance wait handle on shutdown.
- **Performance & Background Polling Optimization**:
  - Refactored `TrayScrollHook`: Removed global mouse move structure marshaling across the entire OS. The hook now returns immediately for non-wheel messages, eliminating millions of P/Invoke marshal operations and zeroing background hook CPU usage.
  - Refactored `NightLightService` registry watcher into a purely event-driven model. Removed the 1-second timeout loop and repetitive allocations, keeping the thread fully suspended at 0% CPU until a genuine Windows registry change occurs.
  - Optimized Prevent Sleep timers: Eliminated redundant duplicate keep-awake heartbeat wakeups and paused the 1-second UI timer when sleep prevention is set to "Forever".
  - Increased base schedule check interval from 15s to 30s to reduce unnecessary timer wakeups.
- **Security & Stability Hardening**:
  - Added startup safety recovery for Windows Console Lock Display Timeout (`VIDEOCONLOCK`): Automatically detects and restores timeout to 60s if the process was abruptly terminated while displays were powered down.
  - Implemented automatic log file rotation in `App.Log()` with a 5 MB cap to prevent unbounded disk growth.

---

## [1.1.12] - 2026-09-23

### Fixed
- **External Monitor Brightness Control in Single-Display Mode on Laptops**:
  - Resolved an issue on laptops where external monitor brightness control worked in dual-screen extended mode, but had no effect when used as the sole display ("Second screen only" via `Win+P` or clamshell mode with laptop lid closed).
  - **Low-Level VESA MCCS VCP 0x10 Fallback**: Added automatic fallback to `SetVCPFeature(0x10)` and `GetVCPFeatureAndVCPFeatureReply(0x10)`. When GPU drivers (such as Intel Iris Xe, NVIDIA Optimus, or AMD) fail or reject high-level `SetMonitorBrightness` calls in single-display mode, Luminark sends the raw Luminance opcode directly across the I2C bus.
  - **Persistent PnP Hardware ID Generation**: Replaced GDI's dynamic adapter index (`DISPLAY1` vs `DISPLAY2`) with permanent monitor PnP Hardware IDs (`EnumDisplayDevices`). This prevents Windows from renumbering external displays upon topology changes and eliminates zombie duplicate inactive monitor cards with dead handles.
  - **Automatic Physical Handle Re-acquisition**: If a display topology change or driver reset invalidates a monitor's physical handle, Luminark automatically re-queries the physical monitor handle for that display and retries the command.
  - **Inactive Monitor Command Filtering**: Master brightness and batch adjustments now strictly skip inactive/disconnected monitors (`!mon.IsActive`), eliminating I2C bus contention from invalid handles.

---

## [1.1.11] - 2026-09-22

### Fixed
- **Native Screen Off via Windows Console Lock Timeout (`VIDEOCONLOCK`)**:
  - Replaced the temporary 0% WMI brightness dimming and eliminated `SC_MONITORPOWER` sleep triggers.
  - Monitors (both internal laptop display and external monitors) are completely powered down by the OS (backlight 100% off) using Windows' native Console Lock Display Off Timeout (`8EC4B3A5-6868-48c2-BE75-4F3044BE88A7`) configured to 1 second via `powrprof.dll`.
  - Because display power-down occurs via native idle display timeout rather than an explicit user `SleepButton` command, Windows honors "Never sleep when plugged in" power settings and Luminark's active `PowerRequestExecutionRequired` + `PowerRequestSystemRequired` requests. The PC stays fully awake (CPU running, Wi-Fi connected, background tasks running).
  - Automatically restores `VIDEOCONLOCK` to its original value (e.g. 60s) after displays power down so that when the user wakes the computer to type their password, the lock screen displays immediately at full normal brightness and provides the full timeout to unlock.
  - External monitors also receive direct VESA DDC/CI DPMS standby (`0x04`) on lock and wake (`0x01`) on unlock.

---

## [1.1.10] - 2026-09-22

### Fixed
- **Eliminate Modern Standby Sleep Trigger in "Lock & Screen Off"**:
  - Identified root cause of instant sleep: On Windows 10/11 laptops with S0 Modern Standby, Windows intercepts any `SC_MONITORPOWER (2)` system command as a manual `SleepButton` press, forcing the Intel/AMD SoC into S0ix Modern Standby sleep (suspending Wi-Fi to D3 and pausing CPU/apps).
  - When **Prevent Sleep** is active, Luminark now **never sends `SC_MONITORPOWER`**.
  - **Hardware Display Standby**: External monitors are powered off directly via VESA DDC/CI hardware standby (`VCP 0xD6 = 4`), bypassing Windows OS power messages entirely.
  - **Internal Display Dimming**: Internal laptop displays are dimmed to 0% brightness via WMI when locking, and restored to the previous brightness level upon unlocking.
  - **Persistent Display Pipeline**: Retains `ES_DISPLAY_REQUIRED` and `PowerRequestDisplayRequired` in the kernel so Windows never signals the hardware SoC to enter S0ix sleep.
  - The laptop remains 100% active, network stays connected, and downloads/tasks continue without interruption while screens are dark and workstation is locked.

---

## [1.1.9] - 2026-09-22

### Fixed
- **Keep Laptop Awake During "Lock & Screen Off" on S0 Modern Standby**:
  - Resolved an issue on modern Windows laptops (S0 Low Power Idle / Connected Standby) where pressing "Lock & Screen Off" or turning off monitors resulted in Windows entering Modern Standby sleep despite "Never sleep when plugged in" and "Prevent sleep: Forever".
  - **Windows Away Mode Integration**: Registered `PowerRequestAwayModeRequired` via Kernel Power Request APIs (`kernel32.dll`) and `ES_AWAYMODE_REQUIRED` via `SetThreadExecutionState`. Away Mode ensures the system, CPU, disk, network, and desktop applications run at 100% capacity while screens and audio are powered down.
  - **Independent ThreadPool Heartbeat Timer**: Added a dedicated `System.Threading.Timer` running on the thread pool to reaffirm kernel power requests every 30 seconds, preventing Windows from suspending keep-alive state when the desktop switches to `LogonUI` (lock screen).
  - **VESA DDC/CI Hardware Standby**: External monitors are explicitly signaled to enter standby (`VCP 0xD6 = 4`) and automatically awakened (`VCP 0xD6 = 1`) upon session unlock.
  - **Targeted Monitor Power Commands**: Avoided shell-wide `HWND_BROADCAST` sleep triggers by directing display power-down commands to the application window.

---

## [1.1.8] - 2026-09-22

### Fixed
- **Prevent Unminimized Startup at Windows Boot**:
  - Resolved an issue where secondary or delayed startup triggers caused the main window to unexpectedly restore and pop up on screen at Windows login.
  - Guarded single-instance activation so secondary launches with `--minimized` (or packaged `StartupTask`) exit quietly and never activate the running tray instance.

### Improved
- **Autostart Consolidation & Cleanup**:
  - Standardized autostart strictly to the Windows `Run` registry key.
  - Added automated cleanup routines to detect and remove redundant or legacy shortcuts in `%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup`.

---

## [1.1.7] - 2026-09-20

### Added
- **Video Input Sources Customization & Filtering**:
  - Full management of external monitor video input sources (HDMI, DisplayPort, USB-C, DVI, VGA) in the Main Window.
  - Per-port checkboxes to choose exactly which inputs appear in the quick controls mini window dropdown.
  - User-defined friendly input names (e.g., *"Work Laptop"*, *"Gaming PC"*, *"PS5"*) with instant synchronization across the Main Window and flyout.
  - Connected signal indicator: green checkmark (`✔`) displayed next to inputs reporting an active video signal in both the Main Window and mini window dropdown.
- **Multi-Host Inactive Monitor Retention**:
  - When an external monitor is switched to another host/PC and removed from Windows desktop topology, Luminark retains the display marked with an *"Inactive (Other Input / Device)"* badge.
  - Input selection dropdown remains fully interactive on inactive displays, allowing users to switch back to this host with a single click.
- **Global Hotkey for Lock & Turn Off Screen**:
  - Added configurable global keyboard shortcut (`Win+J` by default) to instantly lock the workstation and power down monitors while maintaining system keep-alive.
  - Shortcut recorder, clear button, and defaults reset in Settings.
  - Shortcut key display string dynamically shown in the system tray context menu.

### Fixed
- **Tray Quick Controls Mini Window Positioning**:
  - Fixed anchor position issues across multi-monitor setups and varied taskbar alignments (top, bottom, left, right).
  - Accurate per-monitor DPI scaling and viewport boundary clamping to ensure 100% visibility at all times.

---

## [1.1.6] - 2026-09-19

### Added
- **Lock-Aware Sleep Prevention (Display Off While PC Awakens)**:
  - Intelligently detects workstation lock and unlock events (`SystemEvents.SessionSwitch` and `WTSQuerySessionInformationW`).
  - When workstation is locked (`Win + L` or screen saver lock):
    - Automatically releases display keep-alive requests (`PowerRequestDisplayRequired` and `ES_DISPLAY_REQUIRED`), allowing monitors to turn off and save power.
    - Pauses the 30-second heartbeat mouse nudge to avoid unwanted display wakeups.
    - Firmly retains kernel `PowerRequestSystemRequired` and `PowerRequestExecutionRequired` so CPU execution, background downloads, and active tasks continue uninterrupted without entering sleep or being throttled by Windows 11 Modern Standby (DAM).
  - When workstation is unlocked:
    - Instantly restores display keep-alive requests and resumes the heartbeat pulse.

---

## [1.1.5] - 2026-09-19

### Fixed
- **Startup Crash (Missing app.ico Resource)**:
  - Resolved `XamlParseException` on application startup caused by missing embedded `assets/app.ico` resource.
  - Added `assets\app.ico` to assembly `<Resource>` and `<Content>` item groups in project file.
  - Implemented safe, defensive window icon loading in code-behind with multi-tier fallback (pack URI -> relative file -> system default) to prevent startup failures.

---

## [1.1.4] - 2026-09-19

### Added
- **Kernel Power Availability Requests (Modern Standby / S0 Support)**:
  - Upgraded sleep prevention engine to modern Windows Kernel Power Requests (`PowerCreateRequest`, `PowerSetRequest`).
  - Bulletproof display and system sleep prevention on Windows 11 Modern Standby (S0 Low Power Idle) devices.
  - Prevents Desktop Activity Moderator (DAM) process throttling and background suspension.
  - Non-intrusive 30-second micro-input heartbeat pulse to keep legacy display idle timers refreshed.
  - Reaffirms awake state across OS power transitions and session switch events.
- **Automated .NET 8 Desktop Runtime Bootstrapping**:
  - Inno Setup installer now automatically detects missing .NET 8 Desktop Runtime (x64) and downloads/installs it silently during setup.
- **Native WinGet Dependencies**:
  - Declared `Microsoft.DotNet.DesktopRuntime.8` package dependency in WinGet manifests for automatic runtime resolution.

### Changed
- **Lightweight Standalone Installer**:
  - `Luminark-Setup-v1.1.4.exe` reduced from 53.2 MB to 7.48 MB (~86% reduction) using framework-dependent publishing.
- **Optimized Store MSIX Package**:
  - Stripped unused satellite localization languages and debug symbols to reduce package size.

### Fixed
- **Taskbar Icon Accent Background Plate**:
  - Full suite of unplated taskbar icon assets generated and mapped via Package Resource Index (`resources.pri`).

---

## [1.1.3] - 2026-09-14

### Fixed
- **Intelligent Night Shift & Dark Mode Synchronization**:
  - Fixed issue where schedule evaluation could switch Windows to Light Mode at night when Night Light was running on schedule.
- **Schedule-Aware Night Light Detection**:
  - Night Light state evaluation now accounts for scheduled time windows and sunset/sunrise, accurately reflecting Windows 11 Night Light active periods.
- **First-Launch Local Sun Discovery**:
  - On fresh installs, Luminark automatically initializes daylight hours using Windows location-based sunset and sunrise times.

---

## [1.1.2] - 2026-09-13

### Added
- Multi-monitor hardware brightness synchronization across monitors.
- Tray flyout brightness quick controls.

---

## [1.1.1] - 2026-09-11

### Fixed
- Startup registration and background task scheduler fixes.

---

## [1.1.0] - 2026-09-08

### Added
- Modern Fluent Windows 11 UI with Wpf.Ui controls.
- Dynamic theme synchronization with sunrise/sunset schedules.
- Hardware brightness control via DDC/CI and WMI.
