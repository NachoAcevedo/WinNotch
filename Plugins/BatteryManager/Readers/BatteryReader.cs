using System.IO;

namespace PersonalCards.BatteryManager;

// The providers are a C# port of Halo Battery (https://github.com/HeyOkay/HaloBattery, commit 2251f05),
// MIT licensed: see LICENSE.HaloBattery. Its Python sources document where each protocol comes from.

/// <summary>Reads every supported device once. Runs on a background thread.</summary>
internal static class BatteryReader
{
    private static readonly (string Name, Func<HidBus, IEnumerable<DeviceBattery>> Poll)[] Providers =
    {
        ("Razer", Razer.Poll), ("Audeze", Audeze.Poll), ("WLmouse", WLmouse.Poll), ("MCHOSE", Mchose.Poll),
        ("HyperX Cloud Alpha 2", HyperX.PollAlpha2), ("HyperX Cloud III", HyperX.PollCloud3),
        ("HyperX Cloud II", HyperX.PollCloud2), ("Keychron", Keychron.Poll), ("Pulsar", Pulsar.Poll), ("JBL", Jbl.Poll),
        ("Logitech", Logitech.Poll), ("SteelSeries", SteelSeries.Poll), ("XInput", XInput.Poll),
        ("PlayStation", PlayStation.Poll), ("8BitDo", EightBitDo.Poll), ("Barracuda", Barracuda.Poll),
        ("Nintendo", Nintendo.Poll), ("ASUS", Asus.Poll), ("G-Wolves", GWolves.Poll), ("Lofree", Lofree.Poll),
        ("Astro", Astro.Poll), ("Corsair", Corsair.Poll), ("LAMZU", Lamzu.Poll), ("AM Infinity", AmInfinity.Poll),
        ("SteelSeries Nova Elite", SteelSeriesElite.Poll), ("Logitech Centurion", LogitechCenturion.Poll),
        ("HyperX Cloud III S", HyperX.PollCloud3S), ("NZXT", Nzxt.Poll), ("Steam", Steam.Poll), ("Bluetooth", Bluetooth.Poll)
    };

    /// <param name="errors">One line per provider that failed; the others still count.</param>
    public static BatterySnapshot Read(string historyPath, bool playStationFullMode, CancellationToken token, List<string> errors)
    {
        var history = new BatteryHistory(historyPath, UnixNow());
        var devices = new Dictionary<string, DeviceBattery>();
        var hid = new HidBus(token) { PlayStationFullMode = playStationFullMode };
        foreach (var (name, poll) in Providers)
        {
            try
            {
                foreach (var device in poll(hid).ToList())
                {
                    history.Record(device, UnixNow());
                    devices[device.Key!] = device with { SecondsLeft = history.SecondsLeft(device) };
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                errors.Add($"{name}: {error.GetType().Name}: {error.Message}");
            }
            token.ThrowIfCancellationRequested();
        }
        if (errors.Count == 0) history.Pause(key => !devices.ContainsKey(key));
        history.Save();
        return new BatterySnapshot(devices.Values.ToArray(), errors.Count);
    }

    private static double UnixNow() => (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;
}

internal static class ReaderTools
{
    public static DeviceBattery Device(string key, string name, int? level, bool charging, string kind = "",
        bool approximate = false, bool online = true, string via = "") =>
        new(name, level, charging, online, kind, approximate, key, Via: via);

    /// <summary>A report with these first bytes, padded with zeros.</summary>
    public static byte[] Frame(int length, params byte[] head)
    {
        Array.Resize(ref head, length);
        return head;
    }

    public static bool Begins(this byte[] report, params byte[] prefix) => report.AsSpan().StartsWith(prefix);
    public static int? Percent(int level) => level <= 100 ? level : null;

    /// <summary>Reads until the queue is empty, so that the next reply is ours.</summary>
    public static void Drain(this HidDevice device, int count, int length, int timeoutMs)
    {
        while (count-- > 0 && device.Read(length, timeoutMs).Length > 0) { }
    }

    public static List<HidInfo> GetOrAdd<TKey>(this Dictionary<TKey, List<HidInfo>> groups, TKey key) where TKey : notnull =>
        groups.TryGetValue(key, out var list) ? list : groups[key] = new();
}
