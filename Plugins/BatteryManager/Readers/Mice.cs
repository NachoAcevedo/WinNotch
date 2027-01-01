using System.IO;
using static PersonalCards.BatteryManager.ReaderTools;

namespace PersonalCards.BatteryManager;

/// <summary>WLmouse Beast X family, and the feature-report exchange that LAMZU and G-Wolves share with it.</summary>
internal static class WLmouse
{
    /// <summary>Feature report 0; the reply is A1 00 02 02 00 83 [charging] [level].</summary>
    public static readonly byte[] Request = Frame(65, 0, 0, 0, 0x02, 0x02, 0, 0x83);
    private static readonly Dictionary<int, string> Known = new()
    {
        [0xA887] = "WLmouse Beast X", [0xA868] = "WLmouse Beast X Mini Pro", [0xA880] = "WLmouse Beast X Max"
    };

    /// <summary>One icon per mouse: on its cable it is another USB device, next to its receiver.</summary>
    public static IEnumerable<DeviceBattery> Poll(HidBus hid)
    {
        static bool IsReceiver(IGrouping<int, HidInfo> group) =>
            Known.ContainsKey(group.Key) || group.First().Product.Contains("RECEIVER", StringComparison.OrdinalIgnoreCase);

        string? name = null;
        (int Level, bool Charging)? best = null;
        foreach (var group in hid.Enumerate(0x36A7).GroupBy(info => info.Pid).OrderBy(IsReceiver))
        {
            if (best is { Charging: true } && IsReceiver(group)) continue;     // the mouse is on its cable
            string product = group.First().Product.Trim();
            if (Known.TryGetValue(group.Key, out var known)) name = known;
            else if (name is null && product.Length > 0)
                name = product.Contains("wl", StringComparison.OrdinalIgnoreCase) ? product : "WLmouse " + product;
            var reading = Read(hid, group.ToList());
            if (reading is not null && (best is null || reading.Value.Charging && !best.Value.Charging)) best = reading;
        }
        return best is { } found ? [Device("wlmouse", name ?? "WLmouse", found.Level, found.Charging)] : [];
    }

    private static (int Level, bool Charging)? Read(HidBus hid, List<HidInfo> interfaces)
    {
        foreach (var info in interfaces.Where(info => info.Page == 0xFFFF).OrderBy(info => info.Usage == 0 ? 0 : 1))
        {
            using var device = hid.TryOpen(info.Path);
            if (device is null) continue;
            device.SendFeature(Request);
            for (int i = 0; i < 15; i++)
            {
                hid.Sleep(0.05);
                foreach (int length in new[] { 65, 64 })
                    if (Parse(device.TryGetFeature(0, length)) is { } reading) return reading;
            }
        }
        // Otherwise the mouse sends 03 00 [level] [charging] from time to time: listen for 2 s in total.
        var listen = interfaces.Where(info => info.Page >= 0xFF00).Take(2).ToList();
        foreach (var info in listen)
        {
            using var device = hid.TryOpen(info.Path);
            if (device is null) continue;
            double deadline = hid.Now + 2.0 / listen.Count;
            try
            {
                while (hid.Now < deadline)
                {
                    var report = device.Read(64);
                    foreach (int at in new[] { 0, 1 })
                        if (report.Length >= at + 4 && report[at] == 3 && report[at + 1] == 0 && report[at + 2] <= 100)
                            return (report[at + 2], report[at + 3] != 0);
                    hid.Sleep(0.02);
                }
            }
            catch (IOException) { }
        }
        return null;
    }

    public static (int Level, bool Charging)? Parse(byte[]? reply)
    {
        for (int i = 5; i < reply?.Length - 2; i++)
            if (reply![i] == 0x83 && reply[i - 1] == 0 && reply[i - 2] == 2 && reply[i - 5] is 0xA1 or 0xA2 && reply[i + 2] <= 100)
                return (reply[i + 2], reply[i + 1] != 0);
        return null;
    }
}

/// <summary>LAMZU Maya X, on its 8K dongle or on the cable. Only the ffff collection of interface 2 is written to.</summary>
internal static class Lamzu
{
    public static IEnumerable<DeviceBattery> Poll(HidBus hid)
    {
        foreach (int pid in new[] { 0x001C, 0x001E })        // the cable first
        {
            if (hid.Enumerate(0x373E).FirstOrDefault(info => info.Pid == pid && info.Interface == 2 && info.Page == 0xFFFF) is not { } info) continue;
            using var device = hid.TryOpen(info.Path);
            if (device is null) continue;
            device.SendFeature(WLmouse.Request);
            for (int i = 0; i < 10; i++)
            {
                hid.Sleep(0.05);
                if (WLmouse.Parse(device.TryGetFeature(0, 65)) is { } reading)
                    return [Device("lamzu", "LAMZU Maya X", reading.Level, reading.Charging, "mouse")];
            }
        }
        return [];
    }
}

/// <summary>G-Wolves mice on the shared 8K receiver, on a receiver of their own or on the cable. The request only goes
/// to a collection with a 64-byte feature report.</summary>
internal static class GWolves
{
    private const int SharedReceiver = 0x3854;

    private static readonly Dictionary<int, string> Wired = new()
    {
        [0x5418] = "G-Wolves HTS Plus", [0x5419] = "G-Wolves HTS Plus", [0x5219] = "G-Wolves HTS Plus Pro",
        [0x4718] = "G-Wolves Lycan", [0x4719] = "G-Wolves Lycan", [0x5618] = "G-Wolves HTXU", [0x5619] = "G-Wolves HTXU",
        [0x3619] = "G-Wolves Fenrir Pro", [0x3519] = "G-Wolves Fenrir Asym", [0x2719] = "G-Wolves HTX Mini", [0x4219] = "G-Wolves WARG"
    };

    /// <summary>Models with a receiver of their own. Old ones use another request.</summary>
    internal static readonly (string Name, bool Old, int Cable, int[] Receivers)[] Models =
    {
        ("G-Wolves HTM Plus", false, 0x3808, [0x3817]),
        ("G-Wolves HSK Pro 2.0", false, 0x6808, [0x6817]),
        ("G-Wolves HTXU", false, 0x5608, [0x5617]),
        ("G-Wolves Fenrir Pro", false, 0x3608, [0x3617]),
        ("G-Wolves VUK", true, 0x3908, [0x3917]),
        ("G-Wolves HT-S2", true, 0x7904, [0x7913]),
        ("G-Wolves Fenrir Max", true, 0x3708, [0x3717]),
        ("G-Wolves HTS Ultra", true, 0x5308, [0x5317]),
        ("G-Wolves HTR", true, 0x7704, [0x7713]),
        ("G-Wolves Fenrir", true, 0x3508, [0x3517]),
        ("G-Wolves HT-S2 Pro", true, 0x7908, [0x7917]),
        ("G-Wolves HSK Pro", true, 0x5808, [0x5817, 0x5807]),
        ("G-Wolves HTX Mini", true, 0x2708, [0x2717]),
        ("G-Wolves HTS Plus", true, 0x5408, [0x5417, 0x5407]),
        ("G-Wolves HTX", true, 0x5708, [0x5717, 0x5707]),
        ("G-Wolves HSK Plus", true, 0x5908, [0x5917, 0x5907]),
        ("G-Wolves HSK Lite", true, 0x7204, [0x7203]),
        ("G-Wolves HTR Pro", true, 0x7708, [0x7717]),
        ("G-Wolves HSK Pro ACE", true, 0x5804, [0x5803]),
        ("G-Wolves HTS Plus ACE", true, 0x5404, [0x5403]),
        ("G-Wolves HTX ACE", true, 0x5704, [0x5703]),
        ("G-Wolves HSK Plus ACE", true, 0x5904, [0x5903])
    };

    public static IEnumerable<DeviceBattery> Poll(HidBus hid)
    {
        var infos = hid.Enumerate(0x33E4).ToLookup(info => info.Pid);
        foreach (var (name, old, cable, receivers) in Models.OrderBy(model => model.Receivers[0]))
            foreach (int pid in infos.Select(group => group.Key).Where(pid => pid == cable || receivers.Contains(pid)).OrderBy(pid => pid != cable))
                if (Read(hid, infos[pid], old, pid == cable) is { } reading)
                {
                    yield return Device($"gwolves:{receivers[0]:x4}", name, reading.Level, reading.Charging, "mouse");
                    break;
                }

        // The shared receiver does not say which model it is: only the cable does.
        string shared = "G-Wolves mouse";
        (int Level, bool Charging)? first = null;
        foreach (int pid in infos.Select(group => group.Key).Where(pid => pid == SharedReceiver || Wired.ContainsKey(pid)).OrderBy(pid => pid == SharedReceiver))
        {
            shared = Wired.GetValueOrDefault(pid, shared);
            var reading = Read(hid, infos[pid], false, false);
            first ??= reading;
            if (reading is { Charging: true }) break;
        }
        if (first is { } found) yield return Device("gwolves", shared, found.Level, found.Charging, "mouse");
    }

    private static (int Level, bool Charging)? Read(HidBus hid, IEnumerable<HidInfo> interfaces, bool old, bool cable)
    {
        if (interfaces.FirstOrDefault(info => info.FeatureLength == 65) is not { } info) return null;
        using var device = hid.TryOpen(info.Path);
        if (device is null || device.SendFeature(old ? Frame(65, 0, 0, 0x02, 0x8F, cable ? (byte)0 : (byte)1) : WLmouse.Request) < 0) return null;
        for (int i = 0; i < 15; i++)
        {
            hid.Sleep(0.05);
            var reply = device.TryGetFeature(0, 65);
            if ((old ? ParseOld(reply) : WLmouse.Parse(reply)) is { } reading) return reading;
        }
        return null;
    }

    private static (int Level, bool Charging)? ParseOld(byte[]? reply)
    {
        foreach (int at in new[] { 1, 0 })
            if (reply?.Length > at + 5 && reply[at] == 0xA1 && reply[at + 1] == 0x02 && reply[at + 2] == 0x8F && reply[at + 5] <= 100)
                return (reply[at + 5], reply[at + 4] != 0);
        return null;
    }
}

/// <summary>Angry Miao AM Infinity 8K, on its receiver. No charging flag.</summary>
internal static class AmInfinity
{
    public static IEnumerable<DeviceBattery> Poll(HidBus hid)
    {
        if (hid.Enumerate(0x3151).FirstOrDefault(info => info.Pid == 0x5007 && info.Is(0xFFFF, 2)) is not { } info) return [];
        using var device = hid.TryOpen(info.Path);
        if (device is null) return [];
        foreach (int length in new[] { 65, 67 })
        {
            device.SendFeature(Frame(length, 0, 0xF7));
            hid.Sleep(0.03);
            if (device.TryGetFeature(0x05, 65) is not { Length: >= 4 } reply) continue;
            // Zeros up to the charge; anything else there is junk, and a charge of 0 means no link yet.
            int at = reply[0] == 0x05 ? 3 : 2;
            if (reply.Skip(1).Take(at - 1).All(value => value == 0) && reply[at] > 0)
                return [Device("am_infinity", "AM Infinity 8K Mouse", Math.Min((int)reply[at], 100), false, "mouse")];
        }
        return [];
    }
}

/// <summary>MCHOSE mice: the 5253 and 3837 families, the G7 (A8A5:2255) and the A5 Pro Max (2023).</summary>
internal static class Mchose
{
    public static IEnumerable<DeviceBattery> Poll(HidBus hid)
    {
        var found = new Dictionary<string, DeviceBattery>();
        var groups = new[] { 0x5253, 0x3837, 0xA8A5, 0x2023 }.SelectMany(hid.Enumerate).GroupBy(info => (info.Vid, info.Pid)).ToList();
        foreach (var group in groups)
        {
            var (vid, pid) = group.Key;
            // A8A5 is the vendor of a chip, and only three models of 2023 use this protocol: others get nothing written.
            if (vid == 0xA8A5 && pid != 0x2255 || vid == 0x2023 && pid is not (0xF013 or 0xF015 or 0xF019)) continue;
            string key = vid == 0x5253 ? "mchose" : $"mchose:{vid:x4}";
            string product = groups.Where(other => other.Key.Vid == vid).Select(other => other.First().Product.Trim()).LastOrDefault(name => name.Length > 0, "");
            var collections = vid switch
            {
                0xA8A5 => group.Where(info => info.Page == 0xFF01),
                0x2023 => group.Where(info => info.Page == 0xFFFF),
                _ => group.Where(info => info.Page >= 0xFF00).OrderBy(info => info.Page != 0xFF01).ThenBy(info => info.Usage != 1)
            };
            foreach (var info in collections)
            {
                using var device = hid.TryOpen(info.Path);
                if (device is null) continue;
                var reading = vid switch { 0xA8A5 => ReadG7(hid, device), 0x2023 => ReadA5(hid, device), _ => ReadStatus(hid, device) };
                if (reading is not { } value) continue;
                string name = value.Model == 0x0031 ? "MCHOSE M7 Ultra" : product.Length > 0 ? product
                    : value.Model != 0 ? $"MCHOSE mouse (0x{value.Model:x4})" : "MCHOSE mouse";
                // The same mouse on its dongle and on its cable: charging wins.
                if (!found.TryGetValue(key, out var other) || value.Charging && !other.Charging)
                    found[key] = Device(key, name, value.Level, value.Charging, "mouse");
                break;
            }
        }
        return found.Values;
    }

    /// <summary>Command 06 on feature report 11 or 12, with every byte after the id inverted.</summary>
    private static (int Level, bool Charging, int Model)? ReadStatus(HidBus hid, HidDevice device)
    {
        foreach (var (report, length) in new[] { ((byte)0x11, 21), ((byte)0x12, 65) })
        {
            var request = Enumerable.Repeat((byte)0xFF, length).ToArray();
            (request[0], request[1]) = (report, 0x06 ^ 0xFF);
            for (int attempt = 0; attempt < 4; attempt++)
            {
                device.SendFeature(request);                 // each read needs its own request
                hid.Sleep(0.12);
                if (device.TryGetFeature(report, length) is not { Length: >= 13 } reply || reply[0] is not (0x11 or 0x12) || reply[1] != 0xF9) continue;
                var data = reply.Skip(2).Select(value => (byte)~value).ToArray();
                if ((data[0] | data[1] << 8) is 0x5253 or 0x3837 && data[9] <= 100) return (data[9], data[10] != 0, data[2] | data[3] << 8);
            }
        }
        return null;
    }

    private static (int Level, bool Charging, int Model)? ReadG7(HidBus hid, HidDevice device)
    {
        device.Write(Frame(65, 0x00, 0x55, 0x30, 0xA5, 0x0B, 0x2E, 0x01, 0x01, 0x01));
        for (int i = 0; i < 25; i++)
        {
            hid.Sleep(0.02);
            try
            {
                var reply = device.Read(64);
                if (reply.Length > 9 && reply.Begins(0xAA, 0x30) && reply[8] <= 100) return (reply[8], reply[9] != 0, 0);
            }
            catch (IOException) { }
        }
        return null;
    }

    private static (int Level, bool Charging, int Model)? ReadA5(HidBus hid, HidDevice device)
    {
        var request = Frame(65, 0, 0, 0, 0x02, 0x02, 0x00, 0x83);
        for (int attempt = 0; attempt < 8; attempt++)
        {
            if (attempt is 0 or 3)
            {
                device.SendFeature(request);
                hid.Sleep(0.034);
            }
            if (device.TryGetFeature(0, 65) is { Length: >= 9 } reply)
            {
                int at = reply[0] == 0xA1 ? 0 : 1;
                if (reply[at] == 0xA1 && reply[at + 4] == 0 && reply[at + 5] == 0x83) return (Math.Min((int)reply[at + 7], 100), reply[at + 6] > 0, 0);
            }
            hid.Sleep(0.03);
        }
        return null;
    }
}

/// <summary>Pulsar, ATK, VXE and Hitscan mice: 17-byte frames with report id 08 that add up to 55.</summary>
internal static class Pulsar
{
    private static readonly (int Vid, int Pid, string Name)[] Models =
    {
        (0x3554, 0xF508, "Pulsar X2 V2 Mini (wireless)"), (0x3554, 0xF507, "Pulsar X2 V2 Mini (wired)"),
        (0x3554, 0xF58F, "ATK VXE R1 SE+ (wired)"), (0x3554, 0xF58A, "VXE R1 Pro Max (2.4 GHz)"),
        (0x3554, 0xF58C, "VXE R1 Pro Max (wired)"), (0x373B, 0x1085, "ATK VXE R1 SE+ (2.4 GHz)"),
        (0x3770, 0x0200, "Hitscan Hyperlight (2.4 GHz)"), (0x3770, 0x0100, "Hitscan Hyperlight (wired)"),
        (0x3710, 0x5406, "Pulsar X2 CrazyLight Mini (2.4 GHz)"), (0x3710, 0x3414, "Pulsar X2 CrazyLight Mini (wired)")
    };

    public static IEnumerable<DeviceBattery> Poll(HidBus hid)
    {
        foreach (var (vid, pid, name) in Models)
        {
            var infos = hid.Enumerate(vid).Where(info => info.Pid == pid).ToList();
            if (infos.Count == 0) continue;
            // ff02:0002 first. Windows refuses the frame in a collection with another output length (-1 = not known).
            var ordered = infos.Where(info => info.Is(0xFF02, 2)).Concat(infos).ToList();
            var chosen = ordered.Find(info => info.OutputLength is -1 or 17) ?? ordered[0];
            if (Read(hid, chosen.Path) is { } reply)
                yield return Device($"pulsar:{vid:x4}{pid:x4}", name, reply[6], reply[7] != 0, "mouse");
        }
    }

    private static byte Checksum(byte[] frame) => (byte)(0x55 - frame.Take(16).Sum(value => value));

    private static byte[]? Read(HidBus hid, string path)
    {
        try
        {
            using var device = hid.Open(path);
            device.Drain(4, 17, 30);
            var request = Frame(17, 0x08, 0x04);
            request[16] = Checksum(request);
            device.Write(request);
            for (int i = 0; i < 4; i++)
            {
                var reply = device.Read(17, 250);
                if (reply.Length == 0) return null;
                if (reply.Length == 17 && reply.Begins(0x08, 0x04) && reply[16] == Checksum(reply) && reply[6] <= 100) return reply;
                hid.Sleep(0.02);
            }
        }
        catch (IOException) { }
        return null;
    }
}

/// <summary>ASUS ROG and TUF mice: request 12 07 on the vendor collection of interface 0.</summary>
internal static class Asus
{
    // Older models (Steps) report a level from 0 to 4.
    internal static readonly (string Name, bool Steps, int[] Pids)[] Models =
    {
        ("ROG Gladius III Aimpoint", false, [0x1A72, 0x1A70]),
        ("ROG Gladius III Eva 2", false, [0x1B0C, 0x1B0A]),
        ("ROG Gladius III Wireless", false, [0x197F, 0x197D]),
        ("ROG Chakram X", false, [0x1A1A, 0x1A18]),
        ("ROG Harpe Ace Aim Lab Edition", false, [0x1A94, 0x1A92]),
        ("ROG Keris Wireless Aimpoint", false, [0x1A68, 0x1A66]),
        ("ROG Spatha X", false, [0x1979, 0x1977]),
        ("TUF Gaming M4 Wireless", false, [0x19F4]),
        ("TX Gaming Mouse", false, [0x1A8D]),
        ("TX Gaming Mouse Mini", false, [0x1AF5, 0x1AF3]),
        ("TUF Gaming Mini Miku Edition", false, [0x1C57, 0x1C56]),
        ("ROG Chakram", true, [0x18E5, 0x18E3]),
        ("ROG Keris Wireless", true, [0x1960, 0x195E]),
        ("ROG Keris EVA Edition", true, [0x1A59, 0x1A57]),
        ("ROG Pugio II", true, [0x1908, 0x1906]),
        ("ROG Strix Impact II Wireless", true, [0x1949, 0x1947])
    };

    public static IEnumerable<DeviceBattery> Poll(HidBus hid)
    {
        var found = new Dictionary<string, DeviceBattery>();
        foreach (var info in hid.Enumerate(0x0B05).Where(info => info.Interface == 0 && info.Page >= 0xFF00))
        {
            var (name, steps, _) = Array.Find(Models, model => model.Pids.Contains(info.Pid));
            if (name is null || Read(hid, info.Path, steps) is not { } reading) continue;
            // The same mouse on the cable and on the receiver: charging wins.
            if (!found.TryGetValue(name, out var other) || reading.Charging && !other.Charging)
                found[name] = Device("asus:" + name.ToLowerInvariant().Replace(' ', '-'), name, reading.Level, reading.Charging, "mouse", steps);
        }
        return found.Values;
    }

    private static (int Level, bool Charging)? Read(HidBus hid, string path, bool steps)
    {
        using var device = hid.TryOpen(path);
        if (device is null) return null;
        try { device.Drain(16, 65, 0); }
        catch (IOException) { }
        for (int attempt = 0; attempt < 3; attempt++)
        {
            device.Write(Frame(65, 0x00, 0x12, 0x07));
            for (int i = 0; i < 8; i++)
            {
                var reply = device.Read(65, 300);
                if (reply.Length == 0) break;
                // FF AA = the mouse does not know the command; zeros = off or asleep. The report id may come in front.
                if (reply.Begins(0xFF, 0xAA) || reply.Begins(0, 0xFF, 0xAA) || reply.All(value => value == 0)) return null;
                int at = reply.Begins(0x12, 0x07) ? 0 : reply.Begins(0, 0x12, 0x07) ? 1 : -1;
                if (at < 0) continue;
                if (reply.Length < at + 10) return null;
                int level = reply[at + 4];
                bool charging = reply[at + 9] != 0;
                if (level == 0 && !charging || level > (steps ? 4 : 100)) return null;   // 0 is standby, not empty
                return (steps ? level * 25 : level, charging);
            }
        }
        return null;
    }
}

/// <summary>NZXT Lift Elite Wireless, on its receiver and on its cable: 64-byte reports 4E on ffca:0001.</summary>
internal static class Nzxt
{
    public static IEnumerable<DeviceBattery> Poll(HidBus hid)
    {
        var readings = new List<(int Level, bool Charging)>();
        foreach (int pid in new[] { 0x2101, 0x2129 })
            foreach (var info in hid.Enumerate(0x1E71).Where(info => info.Pid == pid && info.Is(0xFFCA, 1)).Take(2))
                if (Read(hid, info.Path) is { } reading)
                {
                    readings.Add(reading);
                    break;
                }
        // Both ids are the same mouse: the one that charges wins.
        return readings.OrderBy(reading => !reading.Charging).Take(1)
            .Select(reading => Device("nzxt:2101", "NZXT Lift Elite", reading.Level, reading.Charging, "mouse"));
    }

    private static (int Level, bool Charging)? Read(HidBus hid, string path)
    {
        try
        {
            using var device = hid.Open(path);
            device.Drain(3, 64, 1);
            if (device.Write(Frame(64, 0x4E, 0x02, 0x81, 0x00, 0xB0)) < 0) return null;
            for (int i = 0; i < 10; i++)
            {
                var r = device.Read(64, 150);
                if (r.Length == 0 || r.Begins(0x4E, 0xE5)) continue;             // E5 = acknowledgement
                if (r.Length >= 27 && r.Begins(0x4E, 0x02, 0x97) && r[17] <= 100 && r[18] == 0) return (r[17], (r[22] & 1) != 0);
                hid.Sleep(0.02);
            }
        }
        catch (IOException) { }
        return null;
    }
}
