using System.IO;
using System.Windows.Threading;

namespace Lumina.Services;

// One worker owns all I/O for a keyboard, including releasing controls on exit.
internal sealed class LogitechKeys(Dispatcher dispatcher, Action<bool> step) : IDisposable
{
    private CancellationTokenSource? lifetime;
    private Task worker = Task.CompletedTask;

    public void Enable(bool enabled)
    {
        if (enabled == (lifetime != null)) return;
        if (!enabled)
        {
            var closing = lifetime!;
            closing.Cancel();
            worker = worker.ContinueWith(_ => closing.Dispose(), TaskScheduler.Default);
            lifetime = null;
            return;
        }

        lifetime = new CancellationTokenSource();
        var token = lifetime.Token;
        var previous = worker;
        worker = Task.Run(async () =>
        {
            await previous;
            var sessions = new Dictionary<LogitechDevices.Keyboard, (CancellationTokenSource Stop, Task Work)>();
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var keyboards = new HashSet<LogitechDevices.Keyboard>();
                    await LogitechDevices.Discover(keyboard =>
                    {
                        if (!keyboards.Add(keyboard)) return;
                        if (sessions.TryGetValue(keyboard, out var existing))
                        {
                            if (!existing.Work.IsCompleted) return;
                            existing.Stop.Dispose();
                        }
                        var deviceStop = CancellationTokenSource.CreateLinkedTokenSource(token);
                        sessions[keyboard] = (deviceStop, RunDevice(keyboard, deviceStop.Token));
                    }, token);
                    foreach (var (keyboard, session) in sessions.ToArray())
                    {
                        if (keyboards.Contains(keyboard)) continue;
                        session.Stop.Cancel();
                        await session.Work;
                        session.Stop.Dispose();
                        sessions.Remove(keyboard);
                    }
                    await Task.Delay(TimeSpan.FromSeconds(4), token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { App.Log($"Logitech input stopped: {ex.Message}"); }
            finally
            {
                foreach (var session in sessions.Values) session.Stop.Cancel();
                foreach (var session in sessions.Values)
                {
                    await session.Work;
                    session.Stop.Dispose();
                }
            }
        });
    }

    private async Task RunDevice(LogitechDevices.Keyboard keyboard, CancellationToken token)
    {
        try
        {
            using var stream = LogitechDevices.Connect(keyboard.Path);
            await Listen(stream, up => dispatcher.BeginInvoke(() =>
            {
                if (!token.IsCancellationRequested) step(up);
            }), token, keyboard.Address);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { App.Log($"Logitech keyboard unavailable: {ex.Message}"); }
    }

    public void Dispose()
    {
        Enable(false);
        // Keep the process alive briefly for cleanup without blocking the WPF dispatcher.
        if (!worker.IsCompleted)
            new Thread(() => worker.Wait(1500)) { Name = "Keyboard cleanup" }.Start();
    }

    private const byte Down = 0xc7, Up = 0xc8;
    private const int ReportSize = 20;

    internal static async Task Listen(Stream device, Action<bool> step, CancellationToken stop, byte address = 0xff, Action<string>? probe = null)
    {
        byte feature = 0;
        int direction = 0;
        long repeatAt = 0;
        int repeats = 0;
        var buffer = new byte[ReportSize];
        byte sequence = 0;
        var claimed = new List<byte>();

        async Task<byte> Command(byte index, byte function, byte first, byte second, byte flags, CancellationToken cancel)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(500);
            sequence = (byte)(sequence % 15 + 1);
            byte command = (byte)((function << 4) | sequence);
            var request = new byte[ReportSize];
            request[0] = 0x11;
            request[1] = address;
            request[2] = index;
            request[3] = command;
            request[4] = first;
            request[5] = second;
            request[6] = flags;
            try
            {
                await device.WriteAsync(request, timeout.Token);
                await device.FlushAsync(timeout.Token);
                while (true)
                {
                    await device.ReadExactlyAsync(buffer, timeout.Token);
                    if (buffer[0] != 0x11 || buffer[1] != address) continue;
                    if (buffer[2] == 0xff && buffer[3] == index && buffer[4] == command)
                        throw new IOException("HID++ command rejected");
                    if (buffer[2] != index || buffer[3] != command) continue;
                    if (index == 0) return buffer[4];
                    if (buffer[4] == first && buffer[5] == second) return buffer[6];
                }
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                throw new TimeoutException("HID++ reply timed out");
            }
        }

        try
        {
            // Look up REPROG_CONTROLS_V4 and leave other applications' diversions alone.
            feature = await Command(0, 0, 0x1b, 4, 0, stop);
            probe?.Invoke($"REPROG_CONTROLS_V4 index {feature}");
            if (feature == 0) return;
            foreach (byte key in new[] { Down, Up })
            {
                byte current = await Command(feature, 2, 0, key, 0, stop);
                probe?.Invoke($"Brightness control {key:X2}, flags {current:X2}");
                // Temporary and persistent diversions both belong to the existing owner.
                if (probe == null && (current & 0x05) != 0) return;
            }
            if (probe != null) return;
            foreach (byte key in new[] { Down, Up })
            {
                stop.ThrowIfCancellationRequested();
                claimed.Add(key);
                if ((await Command(feature, 3, 0, key, 3, stop) & 1) == 0)
                    throw new IOException("Keyboard did not divert brightness key");
            }

            App.Log($"Logitech brightness keys ready at address {address}");
            while (true)
            {
                // Keep exactly one read outstanding across repeat ticks.
                var read = device.ReadExactlyAsync(buffer, stop).AsTask();
                while (direction != 0 && repeats < 60 && !read.IsCompleted)
                {
                    int delay = (int)Math.Clamp(repeatAt - Environment.TickCount64, 0, 400);
                    if (await Task.WhenAny(read, Task.Delay(delay, stop)) == read) break;
                    if (stop.IsCancellationRequested || read.IsCompleted) break;
                    step(direction > 0);
                    repeats++;
                    repeatAt = Environment.TickCount64 + 90;
                }
                await read;
                if (buffer[0] != 0x11 || buffer[1] != address || buffer[2] != feature || buffer[3] != 0) continue;
                int next = 0;
                for (int i = 4; i < 12; i += 2)
                {
                    if (buffer[i] != 0) continue;
                    if (buffer[i + 1] == Up) next |= 1;
                    if (buffer[i + 1] == Down) next |= 2;
                }
                if (next == 3) next = 0;
                if (next == 2) next = -1;
                if (next == direction) continue;
                direction = next;
                if (direction == 0) continue;
                step(direction == 1);
                repeats = 0;
                repeatAt = Environment.TickCount64 + 400;
            }
        }
        finally
        {
            foreach (byte key in claimed)
            {
                try { await Command(feature, 3, 0, key, 2, CancellationToken.None); }
                catch (Exception ex) { App.Log($"Could not release Logitech key {key:X}: {ex.Message}"); }
            }
        }
    }
}
