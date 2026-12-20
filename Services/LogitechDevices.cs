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

    internal enum Transport { Bluetooth, Unifying, Bolt }
    internal readonly record struct Endpoint(string Path, Transport Kind, ushort Usage);

    internal static Transport? Identify(ushort vendor, ushort product, ushort page, ushort usage)
    {
        if (vendor != 0x046d) return null;
        if (page == 0xff43 && usage == 0x0202) return Transport.Bluetooth;
        if (page != 0xff00 || usage is not (1 or 2)) return null;
        return product switch
        {
            0xc52b or 0xc532 => Transport.Unifying,
            0xc548 => Transport.Bolt,
            _ => null
        };
    }

    // Read the receiver's pairing table without enabling notifications or changing pairings.
    internal static async Task<bool> IsKeyboard(Stream stream, Stream writer, Transport kind, byte slot, CancellationToken stop)
    {
        if (kind == Transport.Bluetooth || slot is < 1 or > 6) throw new ArgumentOutOfRangeException(nameof(slot));
        bool bolt = kind == Transport.Bolt;
        byte register = (byte)(bolt ? 0x50 + slot : 0x20 + slot - 1);
        byte[] report = new byte[20];
        report[0] = 0x10;
        report[1] = 0xff;
        report[2] = 0x83;
        report[3] = 0xb5;
        report[4] = register;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(300);
        try
        {
            await writer.WriteAsync(report.AsMemory(0, 7), limit.Token);
            while (true)
            {
                await stream.ReadExactlyAsync(report, limit.Token);
                if (report[0] != 0x11 || report[1] != 0xff || report[2] != 0x83 ||
                    report[3] != 0xb5 || report[4] != register) continue;
                return (report[bolt ? 5 : 11] & 15) == 1;
            }
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            // Empty slots may answer on the separate short-report interface.
            return false;
        }
    }

    internal readonly record struct Keyboard(string Path, byte Address, Transport Kind);

    // Windows exposes the two report sizes as different HID collections. Match
    // both the USB interface and the instance prefix, even with identical receivers.
    internal static string ReceiverId(string path)
    {
        int collection = path.IndexOf("&col", StringComparison.OrdinalIgnoreCase);
        int instance = path.IndexOf('#', Math.Max(0, collection));
        int end = instance < 0 ? -1 : path.IndexOf('#', instance + 1);
        int suffix = end < 0 ? -1 : path.LastIndexOf('&', end);
        if (collection < 0 || suffix <= instance) throw new IOException("Unexpected receiver interface path");
        return path[..collection] + path[instance..suffix];
    }

    internal static async Task Discover(Action<Keyboard> found, CancellationToken stop)
    {
        var devices = Interfaces().ToArray();
        foreach (var endpoint in devices)
        {
            if (endpoint.Kind == Transport.Bluetooth)
            {
                found(new Keyboard(endpoint.Path, 0xff, endpoint.Kind));
                continue;
            }
            if (endpoint.Usage != 2) continue;
            try
            {
                string id = ReceiverId(endpoint.Path);
                var command = devices.FirstOrDefault(other => other.Kind == endpoint.Kind && other.Usage == 1 &&
                    string.Equals(ReceiverId(other.Path), id, StringComparison.OrdinalIgnoreCase));
                if (command.Path == null) continue;
                using var writer = Connect(command.Path);
                using var reader = Connect(endpoint.Path);
                await ScanSlots(reader, writer, endpoint, found, stop);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                App.Log($"Logitech receiver unavailable: {ex.Message}");
            }
        }
    }

    internal static async Task ScanSlots(Stream reader, Stream writer, Endpoint endpoint,
        Action<Keyboard> found, CancellationToken stop)
    {
        // Empty receiver slots can each take 300 ms to time out. Start listening
        // as soon as the keyboard responds, while the other slots are checked.
        for (byte slot = 1; slot <= 6; slot++)
        {
            if (await IsKeyboard(reader, writer, endpoint.Kind, slot, stop))
                found(new Keyboard(endpoint.Path, slot, endpoint.Kind));
        }
    }

    private static IEnumerable<Endpoint> Interfaces()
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
            var kind = Identify((ushort)info.Vendor, (ushort)info.Product, info.Page, info.Usage);
            if (kind == null) continue;
            var path = new StringBuilder(1024);
            size = (uint)path.Capacity;
            if (ReadPath(handle, 0x20000007, path, ref size) != uint.MaxValue)
                yield return new Endpoint(path.ToString(), kind.Value, info.Usage);
        }
    }
}
