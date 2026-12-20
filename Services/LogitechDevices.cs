using System.IO;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text;

namespace Lumina.Services;

internal static class LogitechDevices
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Entry
    {
        public nint Handle;
        public uint Type;
    }

    [StructLayout(LayoutKind.Sequential, Size = 32)]
    private struct DeviceInfo
    {
        public uint Size, Type, Vendor, Product, Version;
        public ushort Page, Usage;
    }

    [DllImport("user32.dll")]
    private static extern uint GetRawInputDeviceList([Out] Entry[]? entries, ref uint count, uint size);

    [DllImport("user32.dll", EntryPoint = "GetRawInputDeviceInfoW")]
    private static extern uint ReadInfo(nint device, uint command, ref DeviceInfo info, ref uint size);

    [DllImport("user32.dll", EntryPoint = "GetRawInputDeviceInfoW", CharSet = CharSet.Unicode)]
    private static extern uint ReadPath(nint device, uint command, StringBuilder path, ref uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share,
        nint security, FileMode mode, FileOptions options, nint template);

    internal static FileStream Connect(string path)
    {
        var handle = CreateFile(path, 0xc0000000, FileShare.ReadWrite, 0, FileMode.Open, FileOptions.Asynchronous, 0);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException($"Opening Logitech HID failed ({error})");
        }
        try { return new FileStream(handle, FileAccess.ReadWrite, 1, true); }
        catch { handle.Dispose(); throw; }
    }

    internal static IEnumerable<string> Discover()
    {
        uint count = 0;
        uint stride = (uint)Marshal.SizeOf<Entry>();
        if (GetRawInputDeviceList(null, ref count, stride) != 0 || count == 0) yield break;
        var entries = new Entry[count];
        uint found = GetRawInputDeviceList(entries, ref count, stride);
        if (found > entries.Length) yield break;
        for (int i = 0; i < found; i++)
        {
            if (entries[i].Type != 2) continue;
            uint size = (uint)Marshal.SizeOf<DeviceInfo>();
            var info = new DeviceInfo { Size = size };
            var handle = entries[i].Handle;
            if (ReadInfo(handle, 0x2000000b, ref info, ref size) == uint.MaxValue) continue;
            if ((ushort)info.Vendor != 0x046d || info.Page != 0xff43 || info.Usage != 0x0202) continue;
            var path = new StringBuilder(1024);
            size = (uint)path.Capacity;
            if (ReadPath(handle, 0x20000007, path, ref size) != uint.MaxValue)
                yield return path.ToString();
        }
    }
}
