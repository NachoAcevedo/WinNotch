using System.IO;
using static PersonalCards.BatteryManager.ReaderTools;

namespace PersonalCards.BatteryManager;

/// <summary>SteelSeries wireless headsets and mice, without SteelSeries GG.</summary>
internal static class SteelSeries
{
    internal readonly record struct Reading(int? Level, bool Charging)
    {
        public Reading(int level, bool charging = false) : this((int?)level, charging) { }
    }

    /// <summary>Writes a request and returns the first reply that is accepted, or null.</summary>
    private delegate byte[]? Ask(byte[] request, Func<byte[], bool> accept);

    // Request 00 B0 on ffc0:0001. The reply must start with B0: a stray report would read as a level.
    private static readonly Dictionary<int, (string Name, Func<byte[], Reading> Parse)> Headsets = new()
    {
        [0x22A1] = ("Arctis Nova 7", Nova7), [0x2202] = ("Arctis Nova 7", Nova7Steps),
        [0x227E] = ("Arctis Nova 7 Gen 2", Nova7), [0x2206] = ("Arctis Nova 7x", Nova7Steps),
        [0x2258] = ("Arctis Nova 7x", Nova7), [0x229E] = ("Arctis Nova 7x", Nova7), [0x22AD] = ("Arctis Nova 7x", Nova7),
        [0x22A4] = ("Arctis Nova 7X", Nova7Steps), [0x22A5] = ("Arctis Nova 7X", Nova7),
        [0x223A] = ("Arctis Nova 7 Diablo IV", Nova7Steps), [0x22A9] = ("Arctis Nova 7 Diablo IV", Nova7),
        [0x227A] = ("Arctis Nova 7 WoW Edition", Nova7Steps), [0x2232] = ("Arctis Nova 5", Nova5),
        [0x2253] = ("Arctis Nova 5X", Nova5), [0x220A] = ("Arctis Nova 7P", Nova7Steps),
        [0x22A7] = ("Arctis Nova 7P", Nova7), [0x2298] = ("Arctis Nova 7P", Nova7),
        [0x2269] = ("Arctis Nova 3P Wireless", Nova5), [0x226D] = ("Arctis Nova 3X Wireless", Nova5),
        [0x220E] = ("Arctis 7+", Arctis7Plus), [0x2212] = ("Arctis 7+ PS5", Arctis7Plus),
        [0x2216] = ("Arctis 7+ Xbox", Arctis7Plus), [0x2236] = ("Arctis 7+ Destiny", Arctis7Plus),
        [0x230A] = ("Arctis GameBuds", GameBuds), [0x2317] = ("Arctis GameBuds X", GameBuds)
    };

    // Rival 3 family: request 00 AA 01. Aerox family: 00 D2.
    private static readonly Dictionary<int, (string Name, bool Aerox)> Mice = new()
    {
        [0x1830] = ("SteelSeries Rival 3 Wireless", false), [0x1872] = ("SteelSeries Rival 3 Wireless Gen 2", false),
        [0x1838] = ("SteelSeries Aerox 3 Wireless", true), [0x1878] = ("SteelSeries Aerox 3 Wireless CS2 Dragon Lore", true),
        [0x1852] = ("SteelSeries Aerox 5 Wireless", true), [0x185C] = ("SteelSeries Aerox 5 Wireless Destiny 2 Edition", true),
        [0x1860] = ("SteelSeries Aerox 5 Wireless Diablo IV Edition", true), [0x1858] = ("SteelSeries Aerox 9 Wireless", true),
        [0x1874] = ("SteelSeries Aerox 9 Wireless WOW Edition", true)
    };

    // Older headsets: the interfaces that answer, their usage page (0 = any vendor page) and the exchange.
    private static readonly (int Pid, string Name, int[] Interfaces, int Page, Func<Ask, Reading> Exchange)[] Classic =
    {
        (0x12B3, "Arctis 1 Wireless", [3], 0xFF43, Arctis1), (0x12B6, "Arctis 1 Wireless Xbox", [3], 0xFF43, Arctis1),
        (0x12D7, "Arctis 7X", [3], 0xFF43, Arctis1), (0x12D5, "Arctis 7P", [3], 0xFF43, Arctis1),
        (0x12AD, "Arctis 7", [5], 0, Arctis7Linked), (0x1260, "Arctis 7", [5], 0, Arctis7),
        (0x1252, "Arctis Pro Wireless 2019", [5], 0, Arctis7), (0x12C2, "Arctis 9", [0], 0, Arctis9),
        (0x1290, "Arctis Pro Wireless", [0], 0, ProWireless), (0x12E0, "Arctis Nova Pro Wireless", [3, 4], 0, NovaPro),
        (0x12E5, "Arctis Nova Pro Wireless X", [3, 4], 0, NovaPro)
    };

    public static IEnumerable<DeviceBattery> Poll(HidBus hid)
    {
        var infos = hid.Enumerate(0x1038);
        foreach (int pid in infos.Select(info => info.Pid).Distinct().Order())
        {
            bool mouse = Mice.TryGetValue(pid, out var mouseModel), headset = Headsets.TryGetValue(pid, out var headsetModel);
            if (!mouse && !headset) continue;
            // By usage page: the interface number changes between models, but 3 wins when there are several.
            var collections = infos.Where(info => info.Pid == pid && info.Is(0xFFC0, 1)).ToList();
            if ((collections.Find(info => info.Interface == 3) ?? collections.FirstOrDefault()) is not { } info) continue;
            var reading = mouse ? ReadMouse(hid, info.Path, mouseModel.Aerox) : ReadHeadset(hid, info.Path, headsetModel.Parse);
            if (reading.Level is not null)
                yield return Device($"steelseries:{pid:x4}", mouse ? mouseModel.Name : headsetModel.Name, reading.Level,
                    reading.Charging, mouse ? "mouse" : "headset");
        }

        foreach (var (pid, name, interfaces, page, exchange) in Classic)
        {
            foreach (var info in infos.Where(info => info.Pid == pid && interfaces.Contains(info.Interface) &&
                (page != 0 ? info.Page == page : info.Page >= 0xFF00)))
            {
                var (reading, answered) = Run(hid, info.Path, exchange);
                if (!answered) continue;
                // The Nova Pro stations only report nine steps.
                if (reading.Level is not null)
                    yield return Device($"steelseries:{pid:x4}", name, reading.Level, reading.Charging, "headset", pid is 0x12E0 or 0x12E5);
                break;
            }
        }
    }

    private static Reading ReadHeadset(HidBus hid, string path, Func<byte[], Reading> parse)
    {
        try
        {
            using var device = hid.Open(path);
            device.Write([0x00, 0xB0]);
            double end = hid.Now + 1;
            while (hid.Now < end)
                if (device.Read(64, 100) is { Length: > 0 } reply && reply[0] == 0xB0) return parse(reply);
        }
        catch (IOException) { }
        return default;
    }

    private static Reading Nova7(byte[] r) =>                // link 03 = connected; status 00 = off, 01 and 02 = charging
        r.Length < 4 || r[1] != 3 || r[3] == 0 ? default : new(Math.Min((int)r[2], 100), r[3] is 1 or 2);
    private static Reading Nova7Steps(byte[] r) => Nova7(r) is { Level: int level } reading ? new(Math.Min(level, 4) * 25, reading.Charging) : default;
    private static Reading Nova5(byte[] r) => r.Length < 5 || r[1] == 2 ? default : new(Math.Min((int)r[3], 100), r[4] == 1);
    private static Reading Arctis7Plus(byte[] r) => r.Length < 4 || r[1] == 1 ? default : new(Math.Min((int)r[2], 4) * 25, r[3] == 1);

    /// <summary>The lower level of the buds that are out of the case (status 03).</summary>
    private static Reading GameBuds(byte[] r)
    {
        if (r.Length < 7) return default;
        int level = Math.Min(r[3] == 3 ? r[5] : 255, r[4] == 3 ? r[6] : 255);
        return r[3] == 3 || r[4] == 3 ? new(Math.Min(level, 100)) : default;
    }

    private static Reading ReadMouse(HidBus hid, string path, bool aerox)
    {
        byte echo = aerox ? (byte)0xD2 : (byte)0xAA;
        try
        {
            using var device = hid.Open(path);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                device.Write(Frame(64, 0, echo, aerox ? (byte)0 : (byte)1));
                for (int i = 0; i < 6; i++)
                {
                    var reply = device.Read(64, 100);
                    if (reply.Length == 0) continue;
                    var reading = aerox ? Aerox(reply) : Rival3(reply);
                    if (reply[0] == echo || reply.Begins(0, echo) || reading.Level is not null) return reading;
                    break;
                }
            }
        }
        catch (IOException) { }
        return default;
    }

    /// <summary>AA [level] .. [charging], or the same without the echo when the charging byte is 0 or 1.</summary>
    private static Reading Rival3(byte[] r)
    {
        int at = r[0] == 0 && r.Length > 1 ? 1 : 0;
        if (r.Length >= at + 4 && r[at] == 0xAA)
            return r[at + 1] <= 100 ? new(r[at + 1], r[at + 3] != 0) : default;
        return r.Length >= at + 3 && r[at] <= 100 && r[at + 2] <= 1 ? new(r[at], r[at + 2] == 1) : default;
    }

    /// <summary>D2 [level]: bit 7 is charging; 1 to 21 are steps of 5 %, and above that it is a percentage.</summary>
    private static Reading Aerox(byte[] r)
    {
        int at = r[0] == 0 && r.Length > 1 ? 1 : 0;
        if (r.Length < at + 2 || r[at] != 0xD2) return default;
        int value = r[at + 1] & 0x7F;                        // 0 = asleep, not empty
        return value == 0 ? default : new(value > 21 ? Math.Min(value, 100) : (value - 1) * 5, (r[at + 1] & 0x80) != 0);
    }

    // ---- older headsets ----

    private static (Reading Reading, bool Answered) Run(HidBus hid, string path, Func<Ask, Reading> exchange)
    {
        bool answered = false;
        try
        {
            using var device = hid.Open(path);
            return (exchange((request, accept) =>
            {
                device.Write(request);
                double end = hid.Now + 1;
                while (hid.Now < end)
                {
                    if (device.Read(64, 100) is not { Length: > 0 } reply || !accept(reply)) continue;
                    answered = true;
                    return reply;
                }
                return null;
            }), answered);
        }
        catch (IOException) { return (default, answered); }
    }

    private static byte[]? AskEcho(Ask ask, byte report, byte command) =>
        ask([report, command], reply => reply.Length >= 4 && reply.Begins(report, command));

    private static Reading Arctis1(Ask ask) =>               // status 01 = headset off
        AskEcho(ask, 0x06, 0x12) is { } r && r[2] != 1 ? new(Math.Min((int)r[3], 100)) : default;

    private static Reading Arctis7Linked(Ask ask) =>         // link 03 = connected
        AskEcho(ask, 0x06, 0x14) is { } link && link[2] == 3 && AskEcho(ask, 0x06, 0x18) is { } r ? new(Math.Min((int)r[2], 100)) : default;

    private static Reading Arctis7(Ask ask) =>               // 0 while the headset is off
        AskEcho(ask, 0x06, 0x18) is { } r && r[2] != 0 ? new(Math.Min((int)r[2], 100)) : default;

    private static Reading Arctis9(Ask ask) =>               // the raw level goes from 64 to 9A
        ask([0x00, 0x20], r => r.Length >= 5 && r[0] is 0xAA or 0x55) is { } r && r.Begins(0xAA, 0x01)
            ? new((Math.Clamp((int)r[3], 0x64, 0x9A) - 0x64) * 100 / (0x9A - 0x64), r[4] == 1) : default;

    private static Reading ProWireless(Ask ask) =>           // state 02 = off, 04 = on; then the level, 0 to 4
        ask(Frame(31, 0x41, 0xAA), r => r[0] is 2 or 4) is { } state && state[0] == 4 &&
        ask(Frame(31, 0x40, 0xAA), r => r[0] <= 4) is { } r ? new(r[0] * 25) : default;

    private static Reading NovaPro(Ask ask) =>               // level 0 to 8; state 01 = off, 02 = charging, 08 = on battery
        ask([0x06, 0xB0], r => r.Length >= 16 && r[15] is 1 or 2 or 8) is { } r && r[15] != 1 && r[6] <= 8
            ? new(r[6] * 100 / 8, r[15] == 2) : default;
}

/// <summary>Arctis Nova Elite base station: request 01 B0 on interface 3. The answer can arrive at another collection
/// of that interface, so all of them are read.</summary>
internal static class SteelSeriesElite
{
    public static IEnumerable<DeviceBattery> Poll(HidBus hid)
    {
        var devices = new List<(HidInfo Info, HidDevice Device)>();
        try
        {
            foreach (var info in hid.Enumerate(0x1038).Where(info => info.Pid == 0x2244 && info.Interface == 3)
                .OrderBy(info => info.Page == 0xFFC0 ? 0 : info.Page >= 0xFF00 ? 1 : 2).ThenBy(info => info.Page))
                if (hid.TryOpen(info.Path) is { } device) devices.Add((info, device));
            if (devices.Count == 0) return [];
            _ = devices.Any(entry => entry.Info.Page >= 0xFF00 && entry.Device.Write(Frame(64, 0x01, 0xB0)) >= 0);

            (int Level, bool Charging)? battery = null;
            int? power = null;                               // 01 = off, 02 = charging on the cable
            double end = hid.Now + 1;
            while (hid.Now < end && (battery is null || power is null))
            {
                bool any = false;
                foreach (var (_, device) in devices)
                {
                    byte[] r;
                    try { r = device.Read(64); }
                    catch (IOException) { continue; }
                    if (r.Length == 0) continue;
                    any = true;
                    if (r.Length > 15 && r.Begins(0x01, 0xB0))
                    {
                        if (r[6] <= 100) battery = (r[6], r[15] == 2);
                        power = r[14];
                    }
                    else if (r.Length >= 5 && r.Begins(0x07, 0xB7) && r[2] <= 100) battery = (r[2], r[4] == 2);
                    else if (r.Length >= 5 && r.Begins(0x07, 0xB5) && (power = r[4]) == 1) return [];
                }
                if (!any) hid.Sleep(0.01);
            }
            return battery is { } reading && power != 1
                ? [Device("steelseries:2244", "Arctis Nova Elite", reading.Level, reading.Charging || power == 2, "headset")] : [];
        }
        finally { devices.ForEach(entry => entry.Device.Dispose()); }
    }
}
