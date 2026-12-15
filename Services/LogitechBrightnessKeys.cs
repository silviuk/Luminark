using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Threading;
using Microsoft.Win32.SafeHandles;

namespace Lumina.Services
{
    /// <summary>
    /// Makes the brightness keys on Logitech Bluetooth keyboards (e.g. MX Keys) adjust brightness.
    ///
    /// These keys send nothing to Windows on their own. Host software has to "divert" them over
    /// HID++ 2.0 (feature 0x1B04 REPROG_CONTROLS_V4, controls 0xC7 brightness down / 0xC8
    /// brightness up), as Logi Options+ does; the keyboard then reports each press and release
    /// as a HID++ notification, which we read through Raw Input. The divert is temporary: the
    /// keyboard drops it when it reconnects, so we re-arm on device arrival, resume, display
    /// wake and periodically, and hand the keys back when stopped.
    /// </summary>
    public sealed class LogitechBrightnessKeys : IDisposable
    {
        public const int WM_INPUT = 0x00FF;
        public const int WM_INPUT_DEVICE_CHANGE = 0x00FE;

        // HID++ long-report collection of Logitech Bluetooth devices.
        private const ushort HIDPP_PAGE = 0xFF43;
        private const ushort HIDPP_USAGE_LONG = 0x0202;
        private const byte HIDPP_LONG = 0x11;
        private const int HIDPP_LONG_LENGTH = 20;
        private const byte DEVICE_INDEX = 0xFF; // Bluetooth devices answer on index 0xFF
        private const byte SWID = 0x0A;         // our software id, tells our replies from other apps'
        private const ushort FEATURE_REPROG_CONTROLS_V4 = 0x1B04;
        private const ushort CID_BRIGHTNESS_DOWN = 0xC7;
        private const ushort CID_BRIGHTNESS_UP = 0xC8;
        private static readonly ushort[] BrightnessCids = { CID_BRIGHTNESS_DOWN, CID_BRIGHTNESS_UP };

        private static readonly TimeSpan InitialRepeatDelay = TimeSpan.FromMilliseconds(400);
        private static readonly TimeSpan RepeatInterval = TimeSpan.FromMilliseconds(90);
        private const int MaxRepeats = 60; // in case a release report is lost

        private readonly Dispatcher _dispatcher;
        private readonly DispatcherTimer _repeatTimer;
        private readonly DispatcherTimer _rearmDebounce;
        private readonly DispatcherTimer _rearmPeriodic;
        private readonly Dictionary<IntPtr, Keyboard> _keyboards = new();
        private IntPtr _hwnd;
        private bool _running;
        private int _held;        // +1 up, -1 down, 0 none
        private int _repeatCount;

        /// <summary>Raised on the UI thread: true = brightness up, false = brightness down.</summary>
        public event Action<bool>? BrightnessKeyPressed;

        public LogitechBrightnessKeys(Dispatcher dispatcher)
        {
            _dispatcher = dispatcher;
            _repeatTimer = new DispatcherTimer(DispatcherPriority.Input, dispatcher);
            _repeatTimer.Tick += OnRepeatTick;
            _rearmDebounce = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromSeconds(1.5) };
            _rearmDebounce.Tick += (_, _) => { _rearmDebounce.Stop(); Arm(); };
            _rearmPeriodic = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMinutes(5) };
            _rearmPeriodic.Tick += (_, _) => Arm();
        }

        public void Initialize(IntPtr hwnd, bool enabled)
        {
            _hwnd = hwnd;
            SetEnabled(enabled);
        }

        public void SetEnabled(bool enabled)
        {
            if (enabled == _running || _hwnd == IntPtr.Zero) return;

            if (enabled)
            {
                // INPUTSINK: receive input while Luminark is hidden. DEVNOTIFY: hear about reconnects.
                if (!Register(RIDEV_INPUTSINK | RIDEV_DEVNOTIFY, _hwnd))
                {
                    App.Log($"[LogitechBrightnessKeys] RegisterRawInputDevices failed (error={Marshal.GetLastWin32Error()})");
                    return;
                }
                _running = true;
                _rearmPeriodic.Start();
                Arm();
            }
            else
            {
                Stop();
            }
        }

        /// <summary>Re-arm soon, e.g. after resume or display wake, when keyboards tend to reconnect.</summary>
        public void RequestRearm()
        {
            if (!_running) return;
            _rearmDebounce.Stop();
            _rearmDebounce.Start();
        }

        public void HandleDeviceChange(IntPtr wParam)
        {
            if (wParam.ToInt32() == GIDC_ARRIVAL) RequestRearm();
        }

        /// <summary>Call from the window procedure for WM_INPUT. Never marks the message handled.</summary>
        public void HandleRawInput(IntPtr lParam)
        {
            if (!_running) return;
            try
            {
                if (TryReadReport(lParam, out IntPtr device, out byte[]? report) &&
                    _keyboards.TryGetValue(device, out var keyboard))
                {
                    OnReport(keyboard, report!);
                }
            }
            catch (Exception ex)
            {
                App.Log($"[LogitechBrightnessKeys] Raw input error: {ex.Message}");
            }
        }

        private sealed class Keyboard
        {
            public required string Path { get; init; }
            public byte ReprogIndex { get; set; }
            public HashSet<ushort> Diverted { get; } = new();
            public SafeFileHandle? Handle { get; set; }
            // HID++ devices drop a request sent while another is pending, so send one at a time.
            public Queue<byte[]> Pending { get; } = new();
            public byte[]? InFlight { get; set; }
            public DispatcherTimer? Timeout { get; set; }
        }

        /// <summary>Find Logitech Bluetooth keyboards and ask each for its REPROG_CONTROLS_V4 index.</summary>
        private void Arm()
        {
            if (!_running) return;
            foreach (var (device, path) in EnumerateHidppDevices())
            {
                if (!_keyboards.TryGetValue(device, out var keyboard))
                {
                    _keyboards[device] = keyboard = new Keyboard { Path = path };
                }
                // Root feature (index 0), function 0 = getFeature(0x1B04).
                Send(keyboard, Request(0x00, 0, FEATURE_REPROG_CONTROLS_V4 >> 8, FEATURE_REPROG_CONTROLS_V4 & 0xFF));
            }
        }

        private void OnReport(Keyboard keyboard, byte[] r)
        {
            if (r.Length < 8 || r[0] != HIDPP_LONG || r[1] != DEVICE_INDEX) return;
            byte feature = r[2], function = (byte)(r[3] >> 4), swid = (byte)(r[3] & 0x0F);

            // A reply (or HID++ error, feature 0xFF) to our pending request frees the line.
            if (keyboard.InFlight is { } inFlight &&
                ((swid == SWID && feature == inFlight[2] && r[3] == inFlight[3]) ||
                 (feature == 0xFF && r[3] == inFlight[2] && r[4] == inFlight[3])))
            {
                Complete(keyboard);
            }

            if (feature == 0x00 && function == 0 && swid == SWID)
            {
                // getFeature reply: r[4] is the feature index, 0 if unsupported.
                keyboard.ReprogIndex = r[4];
                if (r[4] == 0) return;
                foreach (ushort cid in BrightnessCids)
                {
                    // setCidReporting(cid, divert=1 | divertValid=1, remap=0).
                    Send(keyboard, Request(r[4], 3, cid >> 8, cid & 0xFF, 0x03));
                }
                return;
            }

            if (keyboard.ReprogIndex == 0 || feature != keyboard.ReprogIndex) return;

            if (function == 3 && swid == SWID)
            {
                // setCidReporting reply: record the divert so we only release what we took.
                ushort cid = (ushort)((r[4] << 8) | r[5]);
                if (!BrightnessCids.Contains(cid)) return;
                bool diverted = (r[6] & 0x01) != 0;
                if (diverted ? keyboard.Diverted.Add(cid) : keyboard.Diverted.Remove(cid))
                {
                    App.Log($"[LogitechBrightnessKeys] Control 0x{cid:X2} {(diverted ? "diverted" : "released")}");
                }
            }
            else if (function == 0 && swid == 0)
            {
                // divertedButtonsEvent: up to four held control ids.
                bool up = false, down = false;
                for (int i = 4; i + 1 < 12; i += 2)
                {
                    ushort cid = (ushort)((r[i] << 8) | r[i + 1]);
                    up |= cid == CID_BRIGHTNESS_UP;
                    down |= cid == CID_BRIGHTNESS_DOWN;
                }
                SetHeld(up == down ? 0 : (up ? 1 : -1));
            }
        }

        private void SetHeld(int state)
        {
            if (state == _held) return;
            _held = state;
            _repeatTimer.Stop();
            if (state == 0) return;

            // HID keys do not auto-repeat, so repeat ourselves while the key is held.
            _repeatCount = 0;
            _repeatTimer.Interval = InitialRepeatDelay;
            _repeatTimer.Start();
            BrightnessKeyPressed?.Invoke(state > 0);
        }

        private void OnRepeatTick(object? sender, EventArgs e)
        {
            if (_held == 0 || ++_repeatCount > MaxRepeats)
            {
                _repeatTimer.Stop();
                return;
            }
            _repeatTimer.Interval = RepeatInterval;
            BrightnessKeyPressed?.Invoke(_held > 0);
        }

        private static byte[] Request(byte feature, int function, int p0 = 0, int p1 = 0, int p2 = 0)
        {
            var report = new byte[HIDPP_LONG_LENGTH];
            report[0] = HIDPP_LONG;
            report[1] = DEVICE_INDEX;
            report[2] = feature;
            report[3] = (byte)((function << 4) | SWID);
            report[4] = (byte)p0;
            report[5] = (byte)p1;
            report[6] = (byte)p2;
            return report;
        }

        private void Send(Keyboard keyboard, byte[] report)
        {
            keyboard.Pending.Enqueue(report);
            if (keyboard.InFlight == null) SendNext(keyboard);
        }

        private void SendNext(Keyboard keyboard)
        {
            if (keyboard.InFlight != null || keyboard.Pending.Count == 0) return;

            var report = keyboard.InFlight = keyboard.Pending.Dequeue();
            if (keyboard.Timeout == null)
            {
                keyboard.Timeout = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = TimeSpan.FromSeconds(1.5) };
                keyboard.Timeout.Tick += (_, _) => Complete(keyboard);
            }
            keyboard.Timeout.Stop();
            keyboard.Timeout.Start();

            // Bluetooth writes can block for a moment, so keep them off the UI thread.
            Task.Run(() =>
            {
                lock (keyboard)
                {
                    try
                    {
                        if (keyboard.Handle is not { IsInvalid: false, IsClosed: false })
                        {
                            keyboard.Handle = Open(keyboard.Path, 0);
                        }
                        if (keyboard.Handle == null || !WriteFile(keyboard.Handle, report, (uint)report.Length, out _, IntPtr.Zero))
                        {
                            // Keyboard asleep or gone: reopen on the next attempt.
                            keyboard.Handle?.Dispose();
                            keyboard.Handle = null;
                        }
                    }
                    catch (Exception ex)
                    {
                        App.Log($"[LogitechBrightnessKeys] HID++ write failed: {ex.Message}");
                    }
                }
            });
        }

        private void Complete(Keyboard keyboard)
        {
            keyboard.Timeout?.Stop();
            keyboard.InFlight = null;
            SendNext(keyboard);
        }

        private void Stop()
        {
            if (!_running) return;
            _running = false;
            _rearmPeriodic.Stop();
            _rearmDebounce.Stop();
            _repeatTimer.Stop();
            _held = 0;

            foreach (var keyboard in _keyboards.Values)
            {
                keyboard.Timeout?.Stop();
                keyboard.Pending.Clear();
                keyboard.InFlight = null;
                lock (keyboard)
                {
                    foreach (ushort cid in keyboard.Diverted.ToArray())
                    {
                        Release(keyboard, cid);
                    }
                    keyboard.Handle?.Dispose();
                    keyboard.Handle = null;
                }
            }
            _keyboards.Clear();
            Register(RIDEV_REMOVE, IntPtr.Zero);
        }

        /// <summary>
        /// Gives a key back to the keyboard, waiting for its confirmation. This also runs at exit,
        /// when raw input replies cannot arrive, and a Bluetooth keyboard can drop a request sent
        /// blind, which would leave the key dead until the keyboard reconnects.
        /// </summary>
        private static void Release(Keyboard keyboard, ushort cid)
        {
            // setCidReporting(cid, divert=0 | divertValid=1).
            var request = Request(keyboard.ReprogIndex, 3, cid >> 8, cid & 0xFF, 0x02);
            try
            {
                using var handle = Open(keyboard.Path, FILE_FLAG_OVERLAPPED);
                if (handle == null) return;
                using var stream = new FileStream(handle, FileAccess.ReadWrite, HIDPP_LONG_LENGTH, isAsync: true);

                var r = new byte[HIDPP_LONG_LENGTH];
                Task<int>? read = null; // one outstanding read at a time, so no reply is swallowed
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    stream.Write(request, 0, request.Length);
                    var deadline = DateTime.UtcNow.AddSeconds(1);
                    while (DateTime.UtcNow < deadline)
                    {
                        read ??= stream.ReadAsync(r, 0, r.Length);
                        var remaining = deadline - DateTime.UtcNow;
                        if (remaining <= TimeSpan.Zero || !read.Wait(remaining)) break;
                        read = null;

                        if (r[1] == DEVICE_INDEX && r[2] == request[2] && r[3] == request[3] && r[4] == request[4] && r[5] == request[5])
                        {
                            App.Log($"[LogitechBrightnessKeys] Control 0x{cid:X2} released");
                            return;
                        }
                    }
                }
                App.Log($"[LogitechBrightnessKeys] Control 0x{cid:X2} release not confirmed; it resets when the keyboard reconnects");
            }
            catch (Exception ex)
            {
                App.Log($"[LogitechBrightnessKeys] Releasing control 0x{cid:X2} failed: {ex.Message}");
            }
        }

        public void Dispose() => Stop();

        private static bool Register(uint flags, IntPtr hwnd)
        {
            var devices = new[] { new RAWINPUTDEVICE { usUsagePage = HIDPP_PAGE, usUsage = HIDPP_USAGE_LONG, dwFlags = flags, hwndTarget = hwnd } };
            return RegisterRawInputDevices(devices, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
        }

        private static SafeFileHandle? Open(string path, uint flags)
        {
            var handle = CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero, OPEN_EXISTING, flags, IntPtr.Zero);
            if (!handle.IsInvalid) return handle;
            handle.Dispose();
            return null;
        }

        private static bool TryReadReport(IntPtr hRawInput, out IntPtr device, out byte[]? report)
        {
            device = IntPtr.Zero;
            report = null;
            uint headerSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
            uint size = 0;
            if (GetRawInputData(hRawInput, RID_INPUT, IntPtr.Zero, ref size, headerSize) != 0 || size < headerSize + 8) return false;

            IntPtr buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (GetRawInputData(hRawInput, RID_INPUT, buffer, ref size, headerSize) != size) return false;
                var header = Marshal.PtrToStructure<RAWINPUTHEADER>(buffer);
                if (header.dwType != RIM_TYPEHID) return false;

                // RAWHID: DWORD dwSizeHid; DWORD dwCount; BYTE bRawData[]. HID++ sends one report per message.
                IntPtr hid = buffer + (int)headerSize;
                int reportSize = Marshal.ReadInt32(hid);
                if (reportSize <= 0 || Marshal.ReadInt32(hid, 4) < 1) return false;
                report = new byte[reportSize];
                Marshal.Copy(hid + 8, report, 0, reportSize);
                device = header.hDevice;
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private static IEnumerable<(IntPtr Device, string Path)> EnumerateHidppDevices()
        {
            uint count = 0;
            uint entrySize = (uint)Marshal.SizeOf<RAWINPUTDEVICELIST>();
            if (GetRawInputDeviceList(null, ref count, entrySize) != 0 || count == 0) yield break;
            var list = new RAWINPUTDEVICELIST[count];
            if (GetRawInputDeviceList(list, ref count, entrySize) == unchecked((uint)-1)) yield break;

            foreach (var entry in list)
            {
                if (entry.dwType != RIM_TYPEHID) continue;

                var info = new RID_DEVICE_INFO { cbSize = (uint)Marshal.SizeOf<RID_DEVICE_INFO>() };
                uint infoSize = info.cbSize;
                if (GetRawInputDeviceInfo(entry.hDevice, RIDI_DEVICEINFO, ref info, ref infoSize) == unchecked((uint)-1)) continue;
                if ((info.dwVendorId & 0xFFFF) != 0x046D ||info.usUsagePage != HIDPP_PAGE || info.usUsage != HIDPP_USAGE_LONG) continue;

                uint nameSize = 0;
                GetRawInputDeviceInfo(entry.hDevice, RIDI_DEVICENAME, IntPtr.Zero, ref nameSize);
                if (nameSize == 0) continue;
                IntPtr name = Marshal.AllocHGlobal((int)nameSize * 2);
                try
                {
                    if (GetRawInputDeviceInfo(entry.hDevice, RIDI_DEVICENAME, name, ref nameSize) == unchecked((uint)-1)) continue;
                    yield return (entry.hDevice, Marshal.PtrToStringUni(name)!);
                }
                finally
                {
                    Marshal.FreeHGlobal(name);
                }
            }
        }

        #region Native

        private const uint RIDEV_REMOVE = 0x00000001;
        private const uint RIDEV_INPUTSINK = 0x00000100;
        private const uint RIDEV_DEVNOTIFY = 0x00002000;
        private const int GIDC_ARRIVAL = 1;
        private const uint RID_INPUT = 0x10000003;
        private const uint RIM_TYPEHID = 2;
        private const uint RIDI_DEVICENAME = 0x20000007;
        private const uint RIDI_DEVICEINFO = 0x2000000b;
        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x1;
        private const uint FILE_SHARE_WRITE = 0x2;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_FLAG_OVERLAPPED = 0x40000000;

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTDEVICE
        {
            public ushort usUsagePage;
            public ushort usUsage;
            public uint dwFlags;
            public IntPtr hwndTarget;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTHEADER
        {
            public uint dwType;
            public uint dwSize;
            public IntPtr hDevice;
            public IntPtr wParam;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTDEVICELIST
        {
            public IntPtr hDevice;
            public uint dwType;
        }

        // RID_DEVICE_INFO with its HID arm laid out inline; sized to the union's largest arm.
        [StructLayout(LayoutKind.Explicit, Size = 32)]
        private struct RID_DEVICE_INFO
        {
            [FieldOffset(0)] public uint cbSize;
            [FieldOffset(4)] public uint dwType;
            [FieldOffset(8)] public uint dwVendorId;
            [FieldOffset(12)] public uint dwProductId;
            [FieldOffset(16)] public uint dwVersionNumber;
            [FieldOffset(20)] public ushort usUsagePage;
            [FieldOffset(22)] public ushort usUsage;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, uint cbSize);

        [DllImport("user32.dll")]
        private static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, IntPtr pData, ref uint pcbSize, uint cbSizeHeader);

        [DllImport("user32.dll", EntryPoint = "GetRawInputDeviceInfoW")]
        private static extern uint GetRawInputDeviceInfo(IntPtr hDevice, uint uiCommand, IntPtr pData, ref uint pcbSize);

        [DllImport("user32.dll", EntryPoint = "GetRawInputDeviceInfoW")]
        private static extern uint GetRawInputDeviceInfo(IntPtr hDevice, uint uiCommand, ref RID_DEVICE_INFO pData, ref uint pcbSize);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetRawInputDeviceList([Out] RAWINPUTDEVICELIST[]? pRawInputDeviceList, ref uint puiNumDevices, uint cbSize);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateFileW")]
        private static extern SafeFileHandle CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
            IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteFile(SafeFileHandle hFile, byte[] lpBuffer, uint nNumberOfBytesToWrite,
            out uint lpNumberOfBytesWritten, IntPtr lpOverlapped);

        #endregion
    }
}
