using System.IO;
using Lumina.Services;

internal static class InputChecks
{
    internal static void Run()
    {
        CheckNightLight();
        CheckKeyboard().GetAwaiter().GetResult();
        Console.WriteLine("PASS: Night Light records, schedule fallback, Bluetooth key handling and release");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static byte[] Record(params byte[] fields) =>
        [0x43, 0x42, 1, 0, 0x2a, 0x2b, 0x0e, (byte)(fields.Length + 5), 0x43, 0x42, 1, 0, .. fields, 0, 0, 0, 0];

    private static void CheckNightLight()
    {
        byte[] times = [0xca, 20, 14, 21, 46, 30, 0, 0xca, 30, 46, 15, 0,
                        0xca, 50, 14, 18, 0, 0xca, 60, 14, 7, 0];
        var custom = Record([2, 1, 0xc2, 10, 0, .. times]);
        var atStart = new TimeSpan(21, 30, 0);
        var atEnd = new TimeSpan(0, 15, 0);
        var schedule = NightLightService.Decode(null, custom, atStart);
        Require(schedule.ScheduleStart == atStart && schedule.ScheduleEnd == atEnd, "Custom clock decoding");
        Require(schedule.IsActive && NightLightService.Decode(null, custom, TimeSpan.Zero).IsActive, "Overnight interval");
        Require(!NightLightService.Decode(null, custom, atEnd).IsActive, "End must be exclusive");
        Require(!NightLightService.Decode(null, Record(times), atStart).IsActive, "Disabled schedule");
        Require(NightLightService.Decode(null, Record([2, 1, .. times]), TimeSpan.FromHours(19)).IsActive,
            "Solar schedule must ignore stored custom hours");
        var manualOff = Record(0xd0, 10, 2, 0xc6, 20, 1);
        var manualOn = Record(16, 0, 0xd0, 10, 2, 0xc6, 20, 1);
        Require(!NightLightService.Decode(manualOff, custom, atStart).IsActive, "Manual off during custom hours");
        Require(NightLightService.Decode(manualOn, custom, atEnd).IsActive, "Manual on outside custom hours");
        Require(NightLightService.Decode(Record(16, 0, 0xc6, 20, 1), null, atEnd).IsActive, "Scheduled on");
        Require(!NightLightService.Decode(Record(0xc6, 20, 1), null, atStart).IsActive, "Scheduled off");
        var invalid = Record(2, 1, 0xc2, 10, 0, 0xca, 20, 14, 24, 0, 0xca, 30, 46, 60, 0);
        var parsed = NightLightService.Decode(null, invalid, atStart);
        Require(parsed.ScheduleStart == null && parsed.ScheduleEnd == null, "Out-of-range clock");
        for (int i = 0; i < manualOn.Length; i++)
            Require(!NightLightService.Decode(manualOn[..i], null, atStart).IsActive, "Partial state");
    }

    private static async Task CheckKeyboard()
    {
        var steps = new List<bool>();
        using var keyboard = new KeyboardStream();
        try { await BluetoothKeys.Listen(keyboard, steps.Add, default); }
        catch (EndOfStreamException) { }
        Require(steps.SequenceEqual(new[] { false, true, true }), "Duplicate, release or successive reports");
        Require(keyboard.Claims.SequenceEqual(new[] { 199, 200, -199, -200 }), "Disconnect cleanup");

        foreach (byte flag in new byte[] { 1, 4 })
        {
            using var busy = new KeyboardStream { ExistingFlags = flag };
            await BluetoothKeys.Listen(busy, steps.Add, default);
            Require(busy.Claims.Count == 0, "Overwrote another application's control");
        }

        using var stop = new CancellationTokenSource();
        using var interrupted = new KeyboardStream { StopOnClaim = stop };
        try { await BluetoothKeys.Listen(interrupted, steps.Add, stop.Token); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Require(interrupted.Claims.SequenceEqual(new[] { 199, -199 }), "Interrupted setup cleanup");
    }

    private sealed class KeyboardStream : MemoryStream
    {
        internal readonly List<int> Claims = new();
        internal byte ExistingFlags { get; init; }
        internal CancellationTokenSource? StopOnClaim { get; init; }
        private readonly Queue<byte[]> reports = new();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            var reply = data.ToArray();
            int function = reply[3] >> 4;
            if (function == 0) reply[4] = 8;
            if (function == 2) reply[6] = ExistingFlags;
            reports.Enqueue(reply);
            if (function == 3)
            {
                bool claim = reply[6] == 3;
                Claims.Add(claim ? reply[5] : -reply[5]);
                if (claim) StopOnClaim?.Cancel();
                if (claim && reply[5] == 200)
                {
                    foreach (byte key in new byte[] { 199, 199, 0, 200, 0, 200 })
                    {
                        var report = new byte[20];
                        report[0] = 17;
                        report[1] = 255;
                        report[2] = 8;
                        report[5] = key;
                        reports.Enqueue(report);
                    }
                }
            }
            return ValueTask.CompletedTask;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> data, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (!reports.TryDequeue(out var report)) return ValueTask.FromResult(0);
            report.CopyTo(data);
            return ValueTask.FromResult(report.Length);
        }
    }
}
