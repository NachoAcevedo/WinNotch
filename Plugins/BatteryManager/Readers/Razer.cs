using System.IO;
using static PersonalCards.BatteryManager.ReaderTools;

namespace PersonalCards.BatteryManager;

/// <summary>Razer devices with a receiver. Protocol: 90-byte feature report (report id 0), as in OpenRazer.</summary>
internal static class Razer
{
    private const int Ok = 2, Busy = 1, DeviceTimeout = 4;
    /// <summary>Every packet read back answered another application (Synapse or RGB software).</summary>
    private const int Foreign = 0x100;
    private const int BlackShark2020 = 0x0528, BlackShark2020Cable = 0x052E, BarracudaPro = 0x053A;
    private static readonly byte[] TransactionIds = { 0x1F, 0x3F, 0xFF, 0x9F, 0x08 };

    // Unknown devices are only asked when their name suggests a battery: some wired ones answer with a made-up value.
    private static readonly string[] WirelessWords =
        { "hyperspeed", "wireless", "receiver", "dongle", "dock", "blackshark", "barracuda", "nari" };

    // The interface that takes the commands on each keyboard; it is asked first.
    private static readonly Dictionary<int, int> KeyboardInterface = new()
    {
        [0x0290] = 2, [0x0296] = 2, [0x02D5] = 2, [0x0292] = 3, [0x0298] = 3, [0x02D7] = 3,
        [0x0271] = 3, [0x0258] = 3, [0x02BA] = 3, [0x02B9] = 3
    };

    /// <summary>Product id to name and preferred transaction id.</summary>
    internal static readonly Dictionary<int, (string Name, byte Transaction)> Known = new()
    {
        [0x0528] = ("Razer BlackShark V2 Pro (2020)", 0x3F),
        [0x0555] = ("Razer BlackShark V2 Pro (2023)", 0x3F),
        [0x0556] = ("Razer BlackShark V2 Pro (2023)", 0x3F),
        [0x0557] = ("Razer BlackShark V2 Pro (2023)", 0x3F),
        [0x00A4] = ("Razer Mouse Dock Pro", 0x1F),
        [0x0290] = ("Razer DeathStalker V2 Pro", 0x9F),
        [0x0292] = ("Razer DeathStalker V2 Pro", 0x1F),
        [0x0296] = ("Razer DeathStalker V2 Pro TKL", 0x9F),
        [0x0298] = ("Razer DeathStalker V2 Pro TKL", 0x1F),
        [0x0271] = ("Razer BlackWidow V3 Mini HyperSpeed", 0x9F),
        [0x0258] = ("Razer BlackWidow V3 Mini HyperSpeed", 0x1F),
        [0x02BA] = ("Razer BlackWidow V4 Mini HyperSpeed", 0x9F),
        [0x02B9] = ("Razer BlackWidow V4 Mini HyperSpeed", 0x1F),
        [0x02D5] = ("Razer BlackWidow V4 Tenkeyless HyperSpeed", 0x9F),
        [0x02D7] = ("Razer BlackWidow V4 Tenkeyless HyperSpeed", 0x1F),
        [0x001F] = ("Razer Naga Epic", 0xFF),
        [0x0024] = ("Razer Mamba (2012)", 0xFF),
        [0x0025] = ("Razer Mamba (2012)", 0xFF),
        [0x0032] = ("Razer Ouroboros", 0xFF),
        [0x003E] = ("Razer Naga Epic Chroma", 0xFF),
        [0x003F] = ("Razer Naga Epic Chroma", 0xFF),
        [0x0044] = ("Razer Mamba", 0xFF),
        [0x0045] = ("Razer Mamba", 0xFF),
        [0x0059] = ("Razer Lancehead", 0x3F),
        [0x005A] = ("Razer Lancehead", 0x3F),
        [0x0062] = ("Razer Atheris", 0x1F),
        [0x006F] = ("Razer Lancehead Wireless", 0x1F),
        [0x0070] = ("Razer Lancehead Wireless", 0x1F),
        [0x0072] = ("Razer Mamba Wireless", 0x3F),
        [0x0073] = ("Razer Mamba Wireless", 0x3F),
        [0x0077] = ("Razer Pro Click", 0x1F),
        [0x0080] = ("Razer Pro Click", 0x1F),
        [0x007A] = ("Razer Viper Ultimate", 0xFF),
        [0x007B] = ("Razer Viper Ultimate", 0xFF),
        [0x007C] = ("Razer DeathAdder V2 Pro", 0x3F),
        [0x007D] = ("Razer DeathAdder V2 Pro", 0x3F),
        [0x0083] = ("Razer Basilisk X HyperSpeed", 0xFF),
        [0x0086] = ("Razer Basilisk Ultimate", 0x1F),
        [0x0088] = ("Razer Basilisk Ultimate", 0x1F),
        [0x008F] = ("Razer Naga Pro", 0x1F),
        [0x0090] = ("Razer Naga Pro", 0x1F),
        [0x0094] = ("Razer Orochi V2", 0x1F),
        [0x009A] = ("Razer Pro Click Mini", 0x1F),
        [0x009C] = ("Razer DeathAdder V2 X HyperSpeed", 0x1F),
        [0x009E] = ("Razer Viper Mini SE", 0x1F),
        [0x009F] = ("Razer Viper Mini SE", 0x1F),
        [0x00A5] = ("Razer Viper V2 Pro", 0x1F),
        [0x00A6] = ("Razer Viper V2 Pro", 0x1F),
        [0x00A7] = ("Razer Naga V2 Pro", 0x1F),
        [0x00A8] = ("Razer Naga V2 Pro", 0x1F),
        [0x00AA] = ("Razer Basilisk V3 Pro", 0x1F),
        [0x00AB] = ("Razer Basilisk V3 Pro", 0x1F),
        [0x00AF] = ("Razer Cobra Pro", 0x1F),
        [0x00B0] = ("Razer Cobra Pro", 0x1F),
        [0x00B3] = ("Razer HyperPolling Dongle", 0x1F),
        [0x00B4] = ("Razer Naga V2 HyperSpeed", 0x1F),
        [0x00B6] = ("Razer DeathAdder V3 Pro", 0x1F),
        [0x00B7] = ("Razer DeathAdder V3 Pro", 0x1F),
        [0x00B8] = ("Razer Viper V3 HyperSpeed", 0x1F),
        [0x00B9] = ("Razer Basilisk V3 X HyperSpeed", 0x1F),
        [0x00BE] = ("Razer DeathAdder V4 Pro", 0x1F),
        [0x00BF] = ("Razer DeathAdder V4 Pro", 0x1F),
        [0x00C0] = ("Razer Viper V3 Pro", 0x1F),
        [0x00C1] = ("Razer Viper V3 Pro", 0x1F),
        [0x00C2] = ("Razer DeathAdder V3 Pro", 0x1F),
        [0x00C3] = ("Razer DeathAdder V3 Pro", 0x1F),
        [0x00C4] = ("Razer DeathAdder V3 HyperSpeed", 0x1F),
        [0x00C5] = ("Razer DeathAdder V3 HyperSpeed", 0x1F),
        [0x00C7] = ("Razer Pro Click V2 Vertical Edition", 0x1F),
        [0x00C8] = ("Razer Pro Click V2 Vertical Edition", 0x1F),
        [0x00CC] = ("Razer Basilisk V3 Pro 35K", 0x1F),
        [0x00CD] = ("Razer Basilisk V3 Pro 35K", 0x1F),
        [0x00D0] = ("Razer Pro Click V2", 0x1F),
        [0x00D1] = ("Razer Pro Click V2", 0x1F),
        [0x00D3] = ("Razer Basilisk Mobile", 0x1F),
        [0x00D4] = ("Razer Basilisk Mobile", 0x1F),
        [0x00D6] = ("Razer Basilisk V3 Pro 35K Phantom Green", 0x1F),
        [0x00D7] = ("Razer Basilisk V3 Pro 35K Phantom Green", 0x1F),
        [0x025A] = ("Razer BlackWidow V3 Pro", 0x3F),
        [0x025C] = ("Razer BlackWidow V3 Pro", 0x9F)
    };

    private readonly record struct Result(int Status, int? Level, bool? Charging);

    public static IEnumerable<DeviceBattery> Poll(HidBus hid)
    {
        var groups = new Dictionary<(int Pid, string Serial), List<HidInfo>>();
        foreach (var info in hid.Enumerate(0x1532))
            groups.GetOrAdd((info.Pid, info.Serial)).Add(info);
        // Collections that Windows re-parents lose their serial: they belong to the only device with that product id.
        foreach (var key in groups.Keys.Where(key => key.Serial == "").ToArray())
        {
            var named = groups.Keys.Where(other => other.Pid == key.Pid && other.Serial != "").ToArray();
            if (named.Length != 1) continue;
            groups[named[0]].AddRange(groups[key]);
            groups.Remove(key);
        }

        foreach (var ((pid, serial), interfaces) in groups)
        {
            bool known = Known.TryGetValue(pid, out var model);
            string name = known ? model.Name : (interfaces[0].Product is { Length: > 0 } product ? product : $"Razer {pid:x4}").Trim();
            string lower = name.ToLowerInvariant();
            // The 2020 charging cable has no battery of its own, and the Barracuda Pro has its own provider.
            if (pid is BlackShark2020Cable or BarracudaPro || !known && !WirelessWords.Any(lower.Contains)) continue;

            bool newBlackShark = pid is 0x0555 or 0x0556;
            Result? result;
            if (pid == BlackShark2020)
                result = PollBlackShark2020(hid, interfaces);    // it rejects the other two protocols
            else if (newBlackShark)
                result = PollBlackShark(hid, interfaces) ?? PollGeneric(hid, pid, interfaces, model.Transaction);
            else
            {
                result = PollGeneric(hid, pid, interfaces, known ? model.Transaction : null);
                if (lower.Contains("blackshark") && result?.Status != Ok &&
                    PollBlackShark(hid, interfaces) is { } headset && (result is null || headset.Status == Ok))
                    result = headset;
            }
            if (result is not { Status: Ok } reading) continue;
            bool approximate = pid == BlackShark2020 && (reading.Level is null || reading.Charging is null);
            yield return Device($"razer:{pid:x4}:{serial}", name, reading.Level, reading.Charging == true,
                KeyboardInterface.ContainsKey(pid) ? "keyboard" : "", approximate);
        }
    }

    private static byte[] Request(byte transaction, byte command)
    {
        var report = Frame(91, 0, 0, transaction, 0, 0, 0, 2, 7, command);   // report id, then the 90 bytes
        report[89] = report.Skip(3).Take(86).Aggregate((byte)0, (crc, value) => (byte)(crc ^ value));
        return report;
    }

    /// <summary>Status and value of one command of the power class (07).</summary>
    private static (int? Status, int? Value) Query(HidBus hid, HidDevice device, byte transaction, byte command)
    {
        var request = Request(transaction, command);
        device.SendFeature(request);
        int sends = 1, foreign = 0;
        double deadline = hid.Now + 1;
        hid.Sleep(0.06);
        while (true)
        {
            var data = device.TryGetFeature(0, 91);
            if (data is null || data.Length < 90) return (null, null);
            int at = data.Length >= 91 ? 1 : 0;
            int status = data[at];
            bool ours = data[at + 6] == 7 && data[at + 7] == command;
            bool isForeign = status == Ok && !ours;
            if (hid.Now < deadline && (status == Busy || isForeign))
            {
                // The other application may have replaced our request before the device read it: ask again.
                if (isForeign && ++foreign % 4 == 0 && sends < 3)
                {
                    device.SendFeature(request);
                    sends++;
                }
                hid.Sleep(0.08);
                continue;
            }
            return isForeign ? (Foreign, null) : (status, ours ? data[at + 9] : null);
        }
    }

    private static Result? Read(HidBus hid, string path, byte transaction)
    {
        using var device = hid.TryOpen(path);
        if (device is null) return null;
        var (status, raw) = Query(hid, device, transaction, 0x80);
        if (status is null) return null;
        if (status != Ok || raw is null) return new Result(status.Value, null, null);
        var (chargeStatus, charge) = Query(hid, device, transaction, 0x84);
        return new Result(Ok, (int)Math.Round(raw.Value / 255.0 * 100), chargeStatus == Ok && charge is > 0);
    }

    private static Result? PollGeneric(HidBus hid, int pid, List<HidInfo> interfaces, byte? preferred)
    {
        int? keyboard = KeyboardInterface.TryGetValue(pid, out int number) ? number : null;
        var transactions = (preferred is { } first ? new[] { first } : []).Concat(TransactionIds).Distinct().ToArray();
        Result? silent = null;
        // Main and vendor collections first; the ones Windows re-parented (interface -1) last.
        foreach (var info in interfaces.OrderBy(info => keyboard == (info.Interface < 0 ? 99 : info.Interface) ? 0 : 1)
            .ThenBy(info => info.Page is 0x0001 or 0xFF00 ? 0 : 1).ThenBy(info => info.Interface < 0 ? 99 : info.Interface))
        {
            foreach (byte transaction in transactions)
            {
                if (Read(hid, info.Path, transaction) is not { } result) break;   // it rejects feature reports
                if (result.Status is Ok or Foreign) return result;
                if (result.Status != DeviceTimeout) continue;
                silent = result;
                break;
            }
        }
        return silent;
    }

    // ---- BlackShark V2 Pro (2020): 64-byte feature reports with id FF on ff00:0001 ----

    private static Result? PollBlackShark2020(HidBus hid, List<HidInfo> interfaces)
    {
        Result? offline = null;
        foreach (var info in interfaces.Where(info => info.Is(0xFF00, 1)))
        {
            var result = ReadBlackShark2020(hid, info.Path);
            if (result is { Status: Ok }) return result;
            offline = result ?? offline;
        }
        return offline;
    }

    private static Result? ReadBlackShark2020(HidBus hid, string path)
    {
        using var device = hid.TryOpen(path);
        if (device is null || device.SendFeature(Frame(64, 0xFF, 0x0A, 0x00, 0xFD, 0x04, 0x12, 0xF1, 0x02, 0x05)) != 64) return null;
        double deadline = hid.Now + 0.5;
        while (true)
        {
            hid.Sleep(0.1);
            if (device.TryGetFeature(0xFF, 64) is not { } data) return null;
            if (data.Length == 64 && data.Begins(0xFF, 0x0F, 0x05, 0xFE, 0x12, 0x04, 0x1F, 0x08, 0x05))
            {
                if (data[12] == 0 && data[13] == 0) return new Result(DeviceTimeout, null, null);   // no voltage: off
                bool? charging = data[11] switch { 0x09 => true, 0x01 or 0x02 or 0x03 or 0x06 => false, _ => null };
                // The level is not reliable while it charges.
                return new Result(Ok, charging == true ? null : Percent(data[14]), charging);
            }
            if (hid.Now < deadline) continue;
            // With no fresh answer the receiver keeps the old values behind this other header.
            return data.Length == 64 && data.Begins(0xFF, 0x01, 0x00, 0xFE, 0x12, 0x04, 0x1F, 0x08, 0x05)
                ? new Result(DeviceTimeout, null, null) : null;
        }
    }

    // ---- BlackShark V2 Pro (2023): the "PA" protocol, 64-byte reports with id 02 ----

    private static Result? PollBlackShark(HidBus hid, List<HidInfo> interfaces)
    {
        var candidates = interfaces.Where(info => info.Page is 0xFF00 or 0xFF14).ToList();
        Result? asleep = null;
        foreach (var info in candidates.Count > 0 ? candidates : interfaces)
        {
            var (result, accepted) = ReadBlackShark(hid, info.Path);
            if (accepted) return result;             // this collection speaks the protocol, on or off
            asleep ??= result;
        }
        return asleep;
    }

    private static byte[] RemoteMode(bool on) => Frame(64, 0x02, 0x80, 0x07, 0, 0, 0x50, 0x41, 0x0E, 0, 0x02, 0xE1, on ? (byte)1 : (byte)0);

    /// <summary>The reading, and whether the collection accepted a command.</summary>
    private static (Result? Result, bool Accepted) ReadBlackShark(HidBus hid, string path)
    {
        var silent = new Result(DeviceTimeout, null, null);
        var device = hid.TryOpen(path);
        if (device is null) return (null, false);
        try
        {
            // The receiver may be suspended: several attempts, and one reopening.
            bool awake = false;
            for (int round = 0; round < 2 && !awake; round++)
            {
                if (round > 0)
                {
                    device.Dispose();
                    hid.Sleep(0.3);
                    device = hid.TryOpen(path);
                    if (device is null) return (silent, false);
                }
                for (int attempt = 0; attempt < 4 && !awake; attempt++)
                {
                    awake = device.Write(RemoteMode(true)) >= 0;
                    if (!awake) hid.Sleep(0.15 * (attempt + 1));
                }
            }
            if (!awake) return (silent, false);
            hid.Sleep(0.035);
            if (QueryBlackShark(hid, device, 0x21) is not { } battery) return (silent, true);
            var charge = QueryBlackShark(hid, device, 0x2A);
            return (new Result(Ok, Math.Min((int)battery, 100), charge is > 0), true);
        }
        finally { device?.Dispose(); }
    }

    private static byte? QueryBlackShark(HidBus hid, HidDevice device, byte command)
    {
        void Remote(bool on)
        {
            device.Write(RemoteMode(on));
            hid.Sleep(0.035);
        }

        try { device.Drain(32, 64, 5); }
        catch (IOException) { }
        Remote(true);                                // the first frame only wakes the radio link
        byte? value = null;
        for (int attempt = 0; attempt < 3 && value is null; attempt++)
        {
            Remote(true);
            if (device.Write(Frame(64, 0x02, 0x80, 8, 0, 0, 0x50, 0x41, 0x08, 0, 0x03, command)) < 0) break;
            double deadline = hid.Now + 0.15;
            while (value is null && hid.Now < deadline)
            {
                byte[] data;
                try { data = device.Read(64, 50); }
                catch (IOException) { continue; }
                // Command echo, 01 (ACK), length and data at 12, or one byte earlier without the report id.
                foreach (int at in new[] { 12, 11 })
                    if (value is null && data.Length > at + 3 && (at == 11 || data[0] == 0x02) && data[at] == command && data[at + 1] == 1)
                        value = data[at + 3];
            }
        }
        Remote(false);
        return value;
    }
}

/// <summary>Razer Barracuda Pro on its 2.4 GHz receiver: its own variant of the "PA" protocol.</summary>
internal static class Barracuda
{
    public static IEnumerable<DeviceBattery> Poll(HidBus hid)
    {
        var info = hid.Enumerate(0x1532).FirstOrDefault(info => info.Pid == 0x053A && info.Page == 0xFF00);
        if (info is null) yield break;
        var reading = Read(hid, info.Path);
        yield return Device("barracuda:053a", "Razer Barracuda Pro (2.4 GHz)", reading?.Level, reading?.Charging == true,
            "headset", online: reading != null);
    }

    private static (int Level, bool Charging)? Read(HidBus hid, string path)
    {
        using var device = hid.TryOpen(path);
        if (device is null) return null;

        void Drain()
        {
            try { device.Drain(8, 64, 20); }
            catch (IOException) { }
        }

        bool Remote(bool on)
        {
            Drain();
            return device.Write(Frame(64, 0x01, 0x80, 0x07, 0x50, 0x41, 0x0E, 0x08, 0x02, 0xE1, on ? (byte)1 : (byte)0)) >= 0;
        }

        byte? Query(byte command)
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                Drain();
                if (device.Write(Frame(64, 0x01, 0x80, 8, 0x50, 0x41, 0x08, 0x08, 0x03, command)) < 0) return null;
                for (int i = 0; i < 6; i++)
                {
                    byte[] data;
                    try { data = device.Read(64, 150); }
                    catch (IOException) { continue; }
                    if (data.Length == 0) continue;
                    // Command echo, 01 (reply) or 02 (notification), length and data at 13, or at 12 without the report id.
                    foreach (int start in data[0] == 0x01 ? new[] { 13 } : new[] { 13, 12 })
                        if (data.Length > start + 3 && data[start] == command && data[start + 1] is 1 or 2 && data[start + 2] is > 0 and <= 32)
                            return data[start + 3];
                }
            }
            return null;
        }

        for (int attempt = 0; ; attempt++)
        {
            if (Remote(true)) break;
            hid.Sleep(0.15 * (attempt + 1));
            if (attempt == 2) return null;
        }
        hid.Sleep(0.05);
        var battery = Query(0x21);
        var charge = battery is null ? null : Query(0x2A);
        Remote(false);
        return battery is byte level and <= 100 ? (level, charge is > 0) : null;
    }
}
