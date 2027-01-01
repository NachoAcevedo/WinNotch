using System.IO;
using static PersonalCards.BatteryManager.ReaderTools;

namespace PersonalCards.BatteryManager;

/// <summary>Keychron Ultra-Link 8K receiver and M5: feature report B3 06, answered by input report B4 06.</summary>
internal static class Keychron
{
    public static IEnumerable<DeviceBattery> Poll(HidBus hid)
    {
        foreach (var (pid, name) in new[] { (0xD028, "Keychron Ultra-Link 8K"), (0xD048, "Keychron M5") })
        {
            var infos = hid.Enumerate(0x3434).Where(info => info.Pid == pid).ToList();
            if (infos.Count > 0 && Read(hid, (infos.Find(info => info.Interface == 4) ?? infos[0]).Path) is { } level)
                yield return Device($"keychron:{pid:x4}", name, level, false);
        }
    }

    private static int? Read(HidBus hid, string path)
    {
        using var device = hid.TryOpen(path);
        for (int attempt = 0; device != null && attempt < 3; attempt++)
        {
            if (attempt > 0) hid.Sleep(0.1);
            device.SendFeature(Frame(64, 0xB3, 0x06));
            var reply = device.Read(64, 500);
            if (reply.Length > 20 && reply.Begins(0xB4, 0x06) && reply[20] <= 100) return reply[20];
        }
        return null;
    }
}

/// <summary>Lofree Hyzen on its 2.4 GHz dongle: transactions on report 04 of ff1c:0092.</summary>
internal static class Lofree
{
    public static IEnumerable<DeviceBattery> Poll(HidBus hid)
    {
        var infos = hid.Enumerate(0x388D);
        if (infos.Any(info => info.Pid == 0x0024)) yield break;      // on its cable the dongle is not read
        foreach (var info in infos.Where(info => info.Pid == 0x0025 && info.Is(0xFF1C, 0x0092)))
        {
            string product = info.Product.Split('@')[0].Trim();
            if (Read(hid, info.Path) is { } level)
                yield return Device("lofree:0025", product.Length > 0 ? "Lofree " + product : "Lofree Hyzen", level, false, "keyboard");
        }
    }

    private static int? Read(HidBus hid, string path)
    {
        using var device = hid.TryOpen(path);
        if (device is null || Command(0xAA) is null or 0) return null;           // AA = is the keyboard on?
        return Command(0x1A) is { } level and <= 100 ? level : null;

        byte[]? Wait(Func<byte[], bool> wanted, double deadline)
        {
            try
            {
                while (hid.Now < deadline)
                    if (device.Read(64, 100) is { Length: >= 2 } report && report[0] == 0x04 && wanted(report)) return report;
            }
            catch (IOException) { }
            return null;
        }

        byte? Command(byte command)
        {
            double deadline = hid.Now + 3;
            device.Write(Frame(32, 0x04, 0, 0, 0x01));                           // start
            if (Wait(r => r.Length >= 4 && r[3] == 0x01, deadline) is null) return null;
            device.Write(Frame(32, 0x04, 0, 0, command));
            var reply = Wait(r => r.Length > 8 && (r[3] == command || r[3] == 0) && r[5] == 0 && r[6] == 0, deadline);
            device.Write(Frame(32, 0x04, 0, 0, 0x02));                           // end, in any case
            Wait(r => r.Length >= 4 && r[3] == 0x02, Math.Min(deadline, hid.Now + 0.5));
            return reply?[8];
        }
    }
}
