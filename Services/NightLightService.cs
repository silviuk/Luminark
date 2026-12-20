using System;
using System.IO;
using Microsoft.Win32;

namespace Lumina.Services
{
    public class NightLightScheduleInfo
    {
        public bool IsSupported { get; set; }
        public bool IsActive { get; set; }
        internal bool HasLiveState { get; set; }
        internal bool ScheduleEnabled { get; set; }
        internal bool CustomHours { get; set; }
        public TimeSpan? Sunset { get; set; }
        public TimeSpan? Sunrise { get; set; }
        public TimeSpan? ScheduleStart { get; set; }
        public TimeSpan? ScheduleEnd { get; set; }
    }

    public class NightLightService : IDisposable
    {
        private const string CloudStoreRootPath = @"Software\Microsoft\Windows\CurrentVersion\CloudStore\Store\DefaultAccount\Current";
        private const string StateKeyPath = @"Software\Microsoft\Windows\CurrentVersion\CloudStore\Store\DefaultAccount\Current\default$windows.data.bluelightreduction.bluelightreductionstate\windows.data.bluelightreduction.bluelightreductionstate";
        private const string SettingsKeyPath = @"Software\Microsoft\Windows\CurrentVersion\CloudStore\Store\DefaultAccount\Current\default$windows.data.bluelightreduction.settings\windows.data.bluelightreduction.settings";

        public event Action<bool>? StateChanged;

        private readonly RegistryChangeWatcher? _watcher;
        private bool _lastActive;
        private int _disposed;

        public NightLightService(bool watchChanges = true)
        {
            _lastActive = IsNightLightActive();
            if (watchChanges)
                _watcher = new RegistryChangeWatcher(CloudStoreRootPath, OnRegistryChanged);
        }

        private void OnRegistryChanged()
        {
            bool active = IsNightLightActive();
            if (active == _lastActive || Volatile.Read(ref _disposed) != 0) return;
            _lastActive = active;
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (Volatile.Read(ref _disposed) == 0) StateChanged?.Invoke(active);
            });
        }
        public bool IsSupported()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(StateKeyPath);
                return key != null;
            }
            catch
            {
                return false;
            }
        }

        public static bool IsTimeBetween(TimeSpan current, TimeSpan start, TimeSpan end)
        {
            if (start < end)
            {
                return current >= start && current < end;
            }
            else if (start > end)
            {
                // Overnight schedule, e.g. 21:00 to 07:00
                return current >= start || current < end;
            }
            return false;
        }

        public bool IsNightLightActive()
        {
            return GetNightLightInfo().IsActive;
        }

        public NightLightScheduleInfo GetNightLightInfo()
        {
            return Decode(ReadData(StateKeyPath), ReadData(SettingsKeyPath), DateTime.Now.TimeOfDay);
        }

        private static byte[]? ReadData(string path)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(path);
                return key?.GetValue("Data") as byte[];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return null;
            }
        }

        // CloudStore wraps a second CB header in a length-prefixed field.
        private static ReadOnlySpan<byte> Payload(ReadOnlySpan<byte> bytes)
        {
            int marker = bytes.IndexOf((ReadOnlySpan<byte>)[0x2a, 0x2b, 0x0e]);
            if (marker < 0 || bytes.Length - marker < 8) return default;
            int length = bytes[marker + 3];
            var inner = bytes[(marker + 4)..];
            if (length < 1 || length > inner.Length - 3 || !inner.StartsWith((ReadOnlySpan<byte>)[0x43, 0x42, 1, 0]))
                return default;
            // The last zero in the inner header is included in the declared length.
            return inner.Slice(4, length - 1);
        }

        private static TimeSpan? Clock(ReadOnlySpan<byte> data, byte field)
        {
            int offset = data.IndexOf((ReadOnlySpan<byte>)[0xca, field]);
            if (offset < 0) return null;
            var time = data[(offset + 2)..];
            int hour = 0, minute = 0;
            if (time is [0x0e, var h, ..])
            {
                hour = h;
                time = time[2..];
            }
            if (time is [0x2e, var m, ..])
            {
                minute = m;
                time = time[2..];
            }
            return time is [0, ..] && hour < 24 && minute < 60
                ? new TimeSpan(hour, minute, 0) : null;
        }

        internal static NightLightScheduleInfo Decode(byte[]? state, byte[]? settings, TimeSpan now)
        {
            var data = Payload(settings);
            var info = new NightLightScheduleInfo
            {
                IsSupported = state != null,
                ScheduleEnabled = data is [2, 1, ..],
                CustomHours = data is [2, 1, 0xc2, 10, 0, ..],
                ScheduleStart = Clock(data, 20),
                ScheduleEnd = Clock(data, 30),
                Sunset = Clock(data, 50),
                Sunrise = Clock(data, 60)
            };

            // A valid off record overrides the clock, including a manual override at night.
            var live = Payload(state);
            bool on = live is [0x10, 0, ..];
            if (on) live = live[2..];
            if (live is [0xd0, 10, 2, ..]) live = live[3..];
            if (live is [0xc6, 20, _, ..])
            {
                info.HasLiveState = true;
                info.IsActive = on;
            }
            else if (info.ScheduleEnabled)
            {
                var start = info.CustomHours ? info.ScheduleStart : info.Sunset;
                var end = info.CustomHours ? info.ScheduleEnd : info.Sunrise;
                if (start.HasValue && end.HasValue)
                    info.IsActive = IsTimeBetween(now, start.Value, end.Value);
                else
                    info.ScheduleEnabled = false;
            }
            return info;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _watcher?.Dispose();
        }
    }
}