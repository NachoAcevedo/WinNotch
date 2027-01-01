using System.IO;
using static PersonalCards.BatteryManager.ReaderTools;

namespace PersonalCards.BatteryManager;

/// <summary>Audeze Maxwell, on its dongle or on the USB-C cable.</summary>
internal static class Audeze
{
    // The protocol has no charging flag, but the headset always charges on the cable: if the cable answers, it charges.
    private static bool IsCable(int pid) => pid is 0x4B1A or 0x4B1E;

    private static readonly byte[] BatteryQuery = [0x06, 0x07, 0x80, 0x05, 0x5A, 0x03, 0x00, 0xD6, 0x0C];
    /// <summary>The initialisation and status sequence of HeadsetControl, for firmware that needs it.</summary>
    private static readonly byte[][] Sequence =
    [
        Short(0x01, 0x09, 0x20), Short(0x01, 0x09, 0x25), [0x06, 0x07, 0x80, 0x05, 0x5A, 0x03, 0x00, 0x07, 0x1C],
        Short(0x01, 0x09, 0x28), Short(0x83, 0x2C, 0x01), Short(0x83, 0x2C, 0x07), [0x06, 0x07, 0x00, 0x05, 0x5A, 0x03, 0x00, 0x07, 0x1C],
        Short(0x01, 0x09, 0x2D), Short(0x01, 0x09, 0x2C), Short(0x01, 0x09, 0x00), Short(0x83, 0x2C, 0x0B),
        Short(0x01, 0x09, 0x24), Short(0x01, 0x09, 0x2F), BatteryQuery,
        Short(0x01, 0x09, 0x22), Short(0x01, 0x09, 0x00), Short(0x83, 0x2C, 0x0B), Short(0x01, 0x09, 0x24),
        Short(0x01, 0x09, 0x2C), Short(0x83, 0x2C, 0x07)
    ];

    private static byte[] Short(byte a, byte b, byte c) => [0x06, 0x08, 0x80, 0x05, 0x5A, 0x04, 0x00, a, b, c];

    public static IEnumerable<DeviceBattery> Poll(HidBus hid)
    {
        // The dongle and the cable are the same headset: the cable is read first and the first answer is enough.
        foreach (var group in hid.Enumerate(0x3329)
            .Where(info => info.Pid is 0x4B19 or 0x4B18 or 0x4B1A or 0x4B1E or 0x4B29 or 0x4B28)
            .GroupBy(info => (info.Pid, info.Serial)).OrderBy(group => !IsCable(group.Key.Pid))
            .ThenBy(group => group.Key.Pid).ThenBy(group => group.Key.Serial, StringComparer.Ordinal))
        {
            var (pid, serial) = group.Key;
            string key = "audeze:" + serial;
            var collections = new Func<HidInfo, bool>[] { info => info.Is(0xFF13, 1), info => info.Page == 0xFF13, info => info.Page >= 0xFF00 }
                .Select(filter => group.Where(filter).ToList()).FirstOrDefault(list => list.Count > 0);
            if (collections is null)
            {
                yield return Device(key, "Audeze Maxwell", null, false, "headset");
                continue;
            }
            // With no headset linked the dongle changes its name, and keeps answering with the last level it had.
            if (!IsCable(pid) && group.Any(info => info.Product.Trim().Equals("Audeze Maxwell Dongle", StringComparison.OrdinalIgnoreCase))) continue;
            bool queryAlone = true;
            int? level = null;
            foreach (var info in collections)
            {
                level = Read(hid, info.Path, ref queryAlone);
                if (level is not null) break;
            }
            if (level is null) continue;
            // Right after it is switched on the headset says 0 %: that is not a level yet.
            yield return level == 0 ? Device(key, "Audeze Maxwell", null, false, "headset", approximate: true)
                : Device(key, "Audeze Maxwell", level, IsCable(pid), "headset");
            yield break;
        }
    }

    private static int? Read(HidBus hid, string path, ref bool queryAlone)
    {
        using var device = hid.TryOpen(path);
        if (device is null) return null;
        bool answered = true;
        int? level = queryAlone ? Run([BatteryQuery]) : null;
        queryAlone = false;                                  // it did not help: the next collection goes straight to the sequence
        return level is null && answered ? Run(Sequence) : level;

        // Level in the newest frame that carries one: older replies stay in the buffer.
        int? Run(byte[][] requests)
        {
            int? newest = null;
            int frames = 0, unanswered = 0;
            foreach (var request in requests)
            {
                device.Write(Frame(62, request));
                if (!Receive() && frames == 0 && ++unanswered >= 3)
                {
                    answered = false;
                    return null;
                }
            }
            Receive();                                       // the last answer arrives a little later
            Receive();
            return newest;

            bool Receive()
            {
                hid.Sleep(0.06);
                byte[] frame;
                try { frame = device.GetInput(0x07, 62); }
                catch (IOException) { return false; }
                if (frame.Length == 0) return false;
                frames++;
                newest = Level(frame) ?? newest;
                return true;
            }
        }
    }

    /// <summary>The byte after the marker D6 0C 00 00.</summary>
    private static int? Level(byte[] frame)
    {
        for (int i = 0; i + 4 < frame.Length; i++)
            if (frame.AsSpan(i).StartsWith(BatteryMarker) && frame[i + 4] <= 100) return frame[i + 4];
        return null;
    }

    private static ReadOnlySpan<byte> BatteryMarker => [0xD6, 0x0C, 0, 0];
}

/// <summary>JBL Quantum 910 Wireless. It has no request: the headset sends its level (report 08) when it wants to, so
/// one reader stays open between scans, and the last level is kept as disconnected until the next one.</summary>
internal static class Jbl
{
    private static Listener? _listener;

    public static IEnumerable<DeviceBattery> Poll(HidBus hid)
    {
        var infos = hid.Enumerate(0x0ECB).Where(info => info.Pid == 0x2088).ToList();
        string? path = (infos.Find(info => info.Is(0xFF13, 1)) ?? infos.FirstOrDefault())?.Path;
        if (_listener is not null && _listener.Path != path) Stop();             // the receiver is gone
        if (path is null) return [];
        _listener ??= new Listener(path);
        _listener.Listen();
        var (level, fresh) = _listener.Take();
        return level is null ? [] : [Device("jbl:2088", "JBL Quantum 910 Wireless", level, false, "headset", online: fresh)];
    }

    /// <summary>Closes the receiver. Called when the plugin is disabled.</summary>
    public static void Stop() => Interlocked.Exchange(ref _listener, null)?.Cancel();

    private sealed class Listener(string path)
    {
        private readonly CancellationTokenSource _stop = new();
        private Task _reading = Task.CompletedTask;
        private int? _level;
        private bool _fresh;

        public string Path => path;
        public void Cancel() => _stop.Cancel();

        /// <summary>Starts reading, or starts again if the receiver failed.</summary>
        public void Listen()
        {
            if (_reading.IsCompleted) _reading = Task.Factory.StartNew(Run, TaskCreationOptions.LongRunning);
        }

        public (int? Level, bool Fresh) Take()
        {
            lock (_stop)
            {
                var result = (_level, _fresh);
                _fresh = false;
                return result;
            }
        }

        private void Run()
        {
            try
            {
                using var device = new HidDevice(path, _stop.Token);
                while (true)
                {
                    var report = device.Read(64, Timeout.Infinite);
                    if (report.Length > 1 && report[0] == 0x08 && report[1] <= 100)
                        lock (_stop) (_level, _fresh) = (report[1], true);
                }
            }
            catch (Exception error) when (error is IOException or OperationCanceledException) { }
        }
    }
}

/// <summary>Corsair receivers, without iCUE: the Void v2 exchange, and the "bragi" one of the Virtuoso headsets and the
/// Dark Core RGB Pro SE mouse.</summary>
internal static class Corsair
{
    private const byte Dongle = 0x08, Paired = 0x09;
    private const byte BatteryProperty = 0x0F, ChargeProperty = 0x10;
    private const int DarkCore = 0x1B7F, VirtuosoSe = 0x0A40;

    public static IEnumerable<DeviceBattery> Poll(HidBus hid)
    {
        var infos = hid.Enumerate(0x1B1C);
        foreach (var (pid, name) in new[]
        {
            (0x2A08, "Corsair Void v2 Wireless"), (0x2A02, "Corsair Virtuoso Max Wireless"), (0x0A97, "Corsair HS80 Max Wireless")
        })
        {
            var mine = infos.Where(info => info.Pid == pid).ToList();
            if (mine.Count > 0 && ReadVoid(hid, (mine.Find(info => info.Interface == 4) ?? mine[0]).Path) is { } level)
                yield return Device($"corsair:{pid:x4}", name, level, false, "headset");
        }

        // The receiver and the cable of one headset share the icon, and the one that charges wins. The cable ids answer
        // on route 08 first and the receivers on 09.
        var found = new Dictionary<string, DeviceBattery>();
        foreach (var (pid, key, name, routes) in new (int, string, string, byte[])[]
        {
            (DarkCore, "corsair:1b7f", "Corsair Dark Core RGB Pro SE", [Paired]),
            (VirtuosoSe, "corsair:virtuoso-se", "Corsair Virtuoso RGB Wireless SE", [Paired]),
            (0x0A3E, "corsair:virtuoso-se", "Corsair Virtuoso RGB Wireless SE", [Paired, Dongle]),
            (0x0A3D, "corsair:virtuoso-se", "Corsair Virtuoso RGB Wireless SE", [Dongle, Paired]),
            (0x0A64, "corsair:virtuoso-xt", "Corsair Virtuoso RGB Wireless XT", [Paired, Dongle]),
            (0x0A62, "corsair:virtuoso-xt", "Corsair Virtuoso RGB Wireless XT", [Dongle, Paired])
        })
        {
            var mine = infos.Where(info => info.Pid == pid).ToList();
            var vendor = mine.Where(info => info.Page == 0xFF42).ToList();
            double deadline = hid.Now + 7;
            foreach (var info in (vendor.Count > 0 ? vendor : mine).OrderBy(info => info.Usage == 1 ? 0 : 1)
                .ThenBy(info => info.Interface == 0 ? 99 : info.Interface))
            {
                if (hid.Now >= deadline) break;
                if (ReadBragi(hid, info.Path, pid, routes, deadline) is not { } reading) continue;
                if (!found.TryGetValue(key, out var other) || reading.Charging && !other.Charging)
                    found[key] = Device(key, name, reading.Level, reading.Charging, pid == DarkCore ? "mouse" : "headset");
                break;
            }
        }
        foreach (var device in found.Values) yield return device;
    }

    private static int? ReadVoid(HidBus hid, string path)
    {
        try
        {
            using var device = hid.Open(path);
            void Send(byte endpoint, byte command) => device.Write(Frame(65, 0x00, 0x02, endpoint, 0x02, command));

            // Firmware query and heartbeats: the handshake that wakes the headset without an audible pop.
            Send(Dongle, 0x13);
            Send(Dongle, 0x12);
            device.Drain(4, 64, 30);
            Send(Paired, 0x12);
            if (device.Read(64, 500).Length == 0) return null;
            device.Drain(4, 64, 30);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                Send(Paired, BatteryProperty);
                var reply = device.Read(64, 500);
                // Tenths of a percent. Sometimes the receiver answers with the id of the headset instead.
                if (reply.Length > 5 && (reply[4] | reply[5] << 8) is > 0 and <= 1000 and var value) return value / 10;
            }
        }
        catch (IOException) { }
        return null;
    }

    private static (int Level, bool Charging)? ReadBragi(HidBus hid, string path, int pid, byte[] routes, double deadline)
    {
        try
        {
            using var device = hid.Open(path);
            device.Drain(4, 64, 30);
            if (pid == VirtuosoSe) OpenSession();

            int? level = null;
            byte route = 0;
            foreach (byte candidate in routes)
            {
                route = candidate;
                if (!Send(BatteryProperty, route)) return null;
                if ((level = Wait(6, Level)) is not null) break;
            }
            // Another application can put the answer to another property on the channel: two answers must agree.
            if (level is null || !Send(BatteryProperty, route)) return null;
            if (Wait(3, Level) is { } second && second != level) return null;
            bool charging = pid != DarkCore && hid.Now < deadline && Send(ChargeProperty, route) &&
                Wait(3, value => value is 1 or 2 ? value : null) == 1;
            return (level.Value, charging);

            static int? Level(int value) => value is > 0 and <= 1000 ? value / 10 : null;

            bool Send(byte property, byte to)
            {
                // The Virtuoso receivers only take the bare 64-byte frame, with one more 02 in front.
                if (pid != DarkCore) return device.Write(Frame(64, 0x02, to, 0x02, property)) > 0;
                return device.Write(Frame(65, 0x00, to, 0x02, property)) > 0 || device.Write(Frame(64, to, 0x02, property)) > 0;
            }

            int? Wait(double window, Func<int, int?> parse)
            {
                double end = hid.Now + Math.Min(window, deadline - hid.Now);
                for (int i = 0; i < 96 && hid.Now < end; i++)
                    if (Value(device.Read(65, 500)) is { } value && parse(value) is { } parsed) return parsed;
                return null;
            }

            void OpenSession()
            {
                foreach (var (property, to) in new[] { ((byte)0x13, Dongle), ((byte)0x12, Dongle), ((byte)0x12, Paired) })
                {
                    if (hid.Now >= deadline || !Send(property, to)) return;
                    double end = hid.Now + Math.Min(0.8, Math.Max(0, deadline - hid.Now));
                    try { for (int i = 0; i < 96 && hid.Now < end; i++) device.Read(65, 500); }
                    catch (IOException) { }
                }
            }
        }
        catch (IOException) { return null; }
    }

    /// <summary>The 16-bit value of an answer: 01 02 00 [value] (Dark Core) or 01 01 02 00 [value] (Virtuoso).</summary>
    private static int? Value(byte[] reply)
    {
        if (reply.Length >= 65) reply = reply[1..];
        if (reply.Length >= 5 && reply.Begins(0x01, 0x02, 0x00)) return reply[3] | reply[4] << 8;
        if (reply.Length >= 6 && reply.Begins(0x01, 0x01, 0x02, 0x00)) return reply[4] | reply[5] << 8;
        return null;
    }
}
