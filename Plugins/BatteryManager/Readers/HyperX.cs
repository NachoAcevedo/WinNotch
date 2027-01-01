using System.IO;
using static PersonalCards.BatteryManager.ReaderTools;

namespace PersonalCards.BatteryManager;

/// <summary>HyperX wireless headsets. Each generation has its own exchange; the collection is always picked by usage.</summary>
internal static class HyperX
{
    private const int Vendor = 0x03F0;

    /// <summary>Cloud II Wireless: 06 FF BB [command] on ff90:0303.</summary>
    public static IEnumerable<DeviceBattery> PollCloud2(HidBus hid)
    {
        foreach (int pid in new[] { 0x0696, 0x018B })
        {
            if (hid.Enumerate(Vendor).FirstOrDefault(info => info.Pid == pid && info.Is(0xFF90, 0x0303)) is not { } info) continue;
            if (Query(0x02) is not { Length: > 7 } battery || battery[7] > 100) continue;
            bool charging = Query(0x03) is { Length: > 4 } charge && charge[4] == 1;
            yield return Device($"hyperx:{pid:x4}", "HyperX Cloud II Wireless", battery[7], charging, "headset");

            byte[]? Query(byte command)
            {
                try
                {
                    using var device = hid.Open(info.Path);
                    device.Write(Frame(52, 0x06, 0xFF, 0xBB, command));
                    hid.Sleep(0.1);
                    var reply = device.Read(20, 1000);
                    return reply.Begins(0x06, 0xFF, 0xBB, command) ? reply : null;
                }
                catch (IOException) { return null; }
            }
        }
    }

    /// <summary>Cloud Alpha 2: 50 02, answered with 51 02 [level] .. [flags], on ff13:ff00.</summary>
    public static IEnumerable<DeviceBattery> PollAlpha2(HidBus hid)
    {
        if (hid.Enumerate(Vendor).FirstOrDefault(info => info.Pid == 0x08BE && info.Is(0xFF13, 0xFF00)) is not { } info) return [];
        try
        {
            using var device = hid.Open(info.Path);
            device.Drain(64, 64, 5);                 // with NGENUITY open the queue is full of other frames
            device.Write(Frame(64, 0x50, 0x02));
            double deadline = hid.Now + 1.5;
            while (hid.Now < deadline)
            {
                var reply = device.Read(64, 150);
                if (reply.Length > 6 && reply.Begins(0x51, 0x02) && reply[2] <= 100)
                    return [Device("hyperx:08be", "HyperX Cloud Alpha 2", reply[2], (reply[6] & 0x80) != 0, "headset")];
            }
        }
        catch (IOException) { }
        return [];
    }

    /// <summary>Cloud III Wireless and Cloud II Core Wireless: 66 89 (battery) and 66 8A (charging) on ff13:0001.
    /// Both ids of a model can answer at once: they are one headset, and the one charging wins.</summary>
    public static IEnumerable<DeviceBattery> PollCloud3(HidBus hid)
    {
        var found = new Dictionary<int, DeviceBattery>();
        foreach (var (pid, shared, name) in new[]
        {
            (0x05B7, 0x05B7, "HyperX Cloud III Wireless"), (0x0C9D, 0x05B7, "HyperX Cloud III Wireless"),
            (0x0795, 0x0995, "HyperX Cloud II Core Wireless"), (0x0995, 0x0995, "HyperX Cloud II Core Wireless")
        })
        {
            if (hid.Enumerate(Vendor).FirstOrDefault(info => info.Pid == pid && info.Is(0xFF13, 0x0001)) is not { } info) continue;
            // Two zeros after the command mean that there is no reading yet.
            if (Query(0x89, 0x0D) is not { Length: > 4 } battery || battery[2] == 0 && battery[3] == 0 || battery[4] > 100) continue;
            bool charging = Query(0x8A, 0x0C) is { Length: > 2 } charge && charge[2] is 1 or 2;
            if (!found.TryGetValue(shared, out var other) || charging && !other.Charging)
                found[shared] = Device($"hyperx:{shared:x4}", name, battery[4], charging, "headset");

            byte[]? Query(byte command, byte response)
            {
                try
                {
                    using var device = hid.Open(info.Path);
                    var request = Frame(62, 0x66, command);
                    // Some dongles take the request only as a feature report ("incorrect function", error 1).
                    if (device.Write(request) < 0 && (device.WriteError != 1 || device.SendFeature(request) < 0)) return null;
                    hid.Sleep(0.1);
                    for (int i = 0; i < 6; i++)
                    {
                        var reply = device.Read(64, 200);
                        if (reply.Begins(0x66, command) || reply.Begins(0x66, response)) return reply;
                    }
                }
                catch (IOException) { }
                return null;
            }
        }
        return found.Values;
    }

    /// <summary>Cloud III S Wireless: output report 0C 02 03 01 00 [command]. The answer can arrive at another
    /// collection of the dongle, so all of them are read.</summary>
    public static IEnumerable<DeviceBattery> PollCloud3S(HidBus hid)
    {
        foreach (int pid in new[] { 0x02CC, 0x06BE })
        {
            var devices = hid.Enumerate(Vendor).Where(info => info.Pid == pid)
                .OrderBy(info => info.Page >= 0xFF00 ? 0 : 1).ThenBy(info => info.Page)
                .Select(info => hid.TryOpen(info.Path)).OfType<HidDevice>().ToList();
            try
            {
                HidDevice? accepts = null;
                if (Ask(0x06, 1, 100) is not { } level) continue;
                yield return Device($"hyperx:{pid:x4}", "HyperX Cloud III S Wireless", level, Ask(0x48, 10, 255) is 1 or 2, "headset");

                int? Ask(byte command, byte notification, int maximum)
                {
                    var request = Frame(64, 0x0C, 0x02, 0x03, 0x01, 0x00, command);
                    if (accepts is null || accepts.Write(request) < 0)
                        accepts = devices.FirstOrDefault(device => device.Write(request) >= 0);
                    if (accepts is null) return null;
                    double end = hid.Now + 1;
                    while (hid.Now < end)
                    {
                        bool any = false;
                        foreach (var device in devices)
                        {
                            byte[] report;
                            try { report = device.Read(64); }
                            catch (IOException) { continue; }
                            if (report.Length == 0) continue;
                            any = true;
                            if (report.Length < 7) continue;
                            int? value = report[0] == 0x0C && report[5] == command ? report[6]
                                : report[0] == 0x0D && report[4] == notification ? report[5] : null;
                            if (value <= maximum) return value;
                        }
                        if (!any) hid.Sleep(0.01);
                    }
                    return null;
                }
            }
            finally { devices.ForEach(device => device.Dispose()); }
        }
    }
}
