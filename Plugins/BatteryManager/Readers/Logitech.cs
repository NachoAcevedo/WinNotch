using System.IO;
using System.Text;
using static PersonalCards.BatteryManager.ReaderTools;

namespace PersonalCards.BatteryManager;

/// <summary>Logitech receivers, cabled devices and headsets over HID++ 2.0, with the HID++ 1.0 registers for older
/// devices. Works next to G HUB. Only reads are ever sent.</summary>
internal static class Logitech
{
    private const double Timeout = 0.6, PingTimeout = 2;
    private const int NameFeature = 0x0005, InfoFeature = 0x0003;
    private const int Unified = 0x1004, Status = 0x1000, Voltage = 0x1001, Adc = 0x1F20;
    private const int OldProtocol = 0x01;                    // error code of a HID++ 1.0 device

    private static readonly HashSet<int> Receivers = new()   // Bolt, Unifying, Nano, Lightspeed
    {
        0xC548, 0xC52B, 0xC532, 0xC52F, 0xC518, 0xC51A, 0xC51B, 0xC521, 0xC525, 0xC526, 0xC52E, 0xC531, 0xC534, 0xC535,
        0xC537, 0xC539, 0xC53A, 0xC53D, 0xC53F, 0xC541, 0xC545, 0xC547, 0xC54D
    };

    private static readonly Dictionary<int, string> Headsets = new()
    {
        [0x0A66] = "Logitech G533", [0x0AC4] = "Logitech G535", [0x0A5C] = "Logitech G633", [0x0A89] = "Logitech G635",
        [0x0A5B] = "Logitech G933", [0x0A87] = "Logitech G935", [0x0AB5] = "Logitech G733", [0x0AFE] = "Logitech G733",
        [0x0B1F] = "Logitech G733", [0x0AA7] = "Logitech G PRO", [0x0AAA] = "Logitech G PRO X", [0x0ABA] = "Logitech G PRO X",
        [0x0AFB] = "Logitech G PRO X 2", [0x0AFC] = "Logitech G PRO X 2"
    };

    // Li-ion discharge curve used by Solaar.
    private static readonly (int Millivolts, int Percent)[] Curve =
    {
        (4186, 100), (4067, 90), (3989, 80), (3922, 70), (3859, 60), (3811, 50), (3778, 40), (3751, 30), (3717, 20),
        (3671, 10), (3646, 5), (3579, 2), (3500, 0)
    };

    private readonly record struct Reading(int? Level, bool Charging, bool Approximate);

    public static IEnumerable<DeviceBattery> Poll(HidBus hid)
    {
        var infos = hid.Enumerate(0x046D);
        // Two receivers of the same kind share the product id: the instance tells them apart.
        var groups = new Dictionary<(int Pid, string Instance), (string? Short, string? Long)>();
        foreach (var info in infos.Where(info => info.Page == 0xFF00 && info.Usage is 1 or 2))
        {
            var key = (info.Pid, info.Instance);
            var paths = groups.GetValueOrDefault(key);
            groups[key] = info.Usage == 1 ? (info.Path, paths.Long) : (paths.Short, info.Path);
        }
        // A headset has only a long collection of its own, used when there is no ff00:0002.
        foreach (var headset in infos.Where(info => Headsets.ContainsKey(info.Pid) &&
            (info.Pid == 0x0AC4 ? info.Is(0x000C, 0x0001) : info.Is(0xFF43, 0x0202))).GroupBy(info => (info.Pid, info.Instance)))
        {
            var paths = groups.GetValueOrDefault(headset.Key);
            if (paths.Long is null) groups[headset.Key] = (paths.Short, headset.Last().Path);
        }

        var found = new Dictionary<string, DeviceBattery>();
        foreach (var ((pid, instance), paths) in groups)
        {
            if (paths.Long is null) continue;
            bool receiver = Receivers.Contains(pid) ||
                infos.First(info => info.Pid == pid).Product.Contains("receiver", StringComparison.OrdinalIgnoreCase);
            string prefix = groups.Keys.Count(key => key.Pid == pid) > 1 ? instance + ":" : "";
            try
            {
                using var channel = new Channel(hid, paths.Short, paths.Long);
                foreach (byte slot in receiver ? new byte[] { 1, 2, 3, 4, 5, 6 } : new byte[] { 0xFF })
                    // The same device on the cable and through the receiver: charging wins.
                    if (Read(channel, pid, slot, prefix) is { } device && (!found.ContainsKey(device.Key!) || device.Charging))
                        found[device.Key!] = device;
            }
            catch (IOException) { }
        }
        return found.Values;
    }

    private static DeviceBattery? Read(Channel channel, int pid, byte slot, string prefix)
    {
        if (channel.Request(slot, 0, 1, PingTimeout) is null)
            return channel.Error == OldProtocol ? ReadRegisters(channel, pid, slot, prefix, "") : null;

        var (ownName, kind, unit) = Identity(channel, slot);
        string name = ownName;
        if (Headsets.TryGetValue(pid, out var headset)) (name, kind) = (name.Length > 0 ? name : headset, "headset");
        foreach (int feature in new[] { Unified, Status, Voltage, Adc })
        {
            byte index = channel.FeatureIndex(slot, feature);
            if (index == 0 || channel.Request(slot, index, feature == Unified ? 1 : 0) is not { } data) continue;
            var reading = Parse(feature, data);
            if (reading.Level is null) continue;
            // The unit id is the same on the receiver and on the cable.
            return Device("logitech:" + prefix + (unit.Length > 0 ? unit : $"{pid:x4}:{slot}"), name.Length > 0 ? name : "Logitech device",
                reading.Level, reading.Charging, kind, reading.Approximate);
        }
        return ReadRegisters(channel, pid, slot, prefix, ownName);
    }

    private static DeviceBattery? ReadRegisters(Channel channel, int pid, byte slot, string prefix, string name)
    {
        foreach (byte register in new byte[] { 0x0D, 0x07 })
        {
            if (channel.ReadRegister(slot, register) is not { } data) continue;
            var reading = register == 0x0D
                ? new Reading(data[0] is > 0 and <= 100 ? data[0] : null, (data[2] & 0xF0) is 0x50 or 0x90, false)
                : new Reading(data[0] switch { 7 => 90, 5 => 50, 3 => 20, 1 => 5, _ => null },
                    (data[1] & 0x21) == 0x21 || (data[1] & 0x22) == 0x22, true);
            if (reading.Level is not null)
                return Device($"logitech:{prefix}{pid:x4}:{slot}", name.Length > 0 ? name : "Logitech device",
                    reading.Level, reading.Charging, approximate: reading.Approximate);
        }
        return null;
    }

    private static (string Name, string Kind, string Unit) Identity(Channel channel, byte slot)
    {
        string name = "", kind = "", unit = "";
        byte index = channel.FeatureIndex(slot, NameFeature);
        if (index != 0)
        {
            int length = channel.Request(slot, index, 0)?[0] ?? 0;
            var text = new List<byte>();
            while (text.Count < length && channel.Request(slot, index, 1, Timeout, (byte)text.Count) is { } part)
                text.AddRange(part.Take(16));
            name = Encoding.UTF8.GetString(text.Take(length).ToArray()).Trim();
            kind = channel.Request(slot, index, 2)?[0] switch { 0 or 2 => "keyboard", 3 or 4 or 5 => "mouse", _ => "" };
        }
        index = channel.FeatureIndex(slot, InfoFeature);
        if (index != 0 && channel.Request(slot, index, 0) is { } info && info.Skip(1).Take(4).Any(value => value != 0))
            unit = Convert.ToHexString(info, 1, 4);
        return (name, kind, unit);
    }

    private static Reading Parse(int feature, byte[] data)
    {
        if (feature is Unified or Status)
        {
            bool charging = data[2] is >= 1 and <= 4;        // a full battery on the charger counts as charging
            if (data[0] is > 0 and <= 100) return new Reading(data[0], charging, false);
            return feature == Unified && data[0] == 0
                ? new Reading(data[1] switch { 8 => 90, 4 => 50, 2 => 20, 1 => 5, _ => null }, charging, true) : default;
        }
        int millivolts = data[0] << 8 | data[1];
        if (feature == Adc && (data[2] & 1) == 0 || millivolts < 2500) return default;   // headset off, or not a voltage
        return new Reading(Percentage(millivolts), (data[2] & (feature == Voltage ? 0x80 : 0x02)) != 0, false);
    }

    private static int Percentage(int millivolts)
    {
        if (millivolts >= Curve[0].Millivolts) return 100;
        for (int i = 1; i < Curve.Length; i++)
        {
            var (high, low) = (Curve[i - 1], Curve[i]);
            if (millivolts >= low.Millivolts)
                return (int)Math.Round(low.Percent + (double)((millivolts - low.Millivolts) * (high.Percent - low.Percent)) /
                    (high.Millivolts - low.Millivolts));
        }
        return 0;
    }

    /// <summary>The short and long HID++ collections of one receiver, cabled device or headset dongle.</summary>
    private sealed class Channel : IDisposable
    {
        private readonly HidBus _hid;
        private readonly HidDevice _long;
        private readonly HidDevice? _short;                  // receivers send their errors as short reports
        private int _software;

        public Channel(HidBus hid, string? shortPath, string longPath)
        {
            _hid = hid;
            _long = hid.Open(longPath);
            _short = shortPath is null ? null : hid.TryOpen(shortPath);
        }

        /// <summary>Error code of the last request; 0 after an answer or a timeout.</summary>
        public int Error { get; private set; }

        public byte[]? Request(byte slot, byte feature, int function, double timeout = Timeout, params byte[] parameters)
        {
            // The software id changes each time, so a late answer to another request never matches.
            _software = (_software + 1) % 6;
            byte tag = (byte)(function << 4 | 0x0A + _software);
            _long.Write(Frame(20, [0x11, slot, feature, tag, .. parameters]));
            return Wait(slot, feature, tag, timeout);
        }

        public byte[]? ReadRegister(byte slot, byte register)
        {
            Error = 0;
            if (_short is null) return null;
            _short.Write([0x10, slot, 0x81, register, 0, 0, 0]);
            return Wait(slot, 0x81, register, Timeout);
        }

        public byte FeatureIndex(byte slot, int feature) =>
            Request(slot, 0, 0, Timeout, (byte)(feature >> 8), (byte)feature)?[0] ?? 0;

        private byte[]? Wait(byte slot, byte command, byte tag, double timeout)
        {
            Error = 0;
            double end = _hid.Now + timeout;
            while (_hid.Now < end)
            {
                foreach (var device in _short is null ? new[] { _long } : new[] { _long, _short })
                {
                    var report = device.Read(64);
                    if (report.Length < 4 || report[1] != slot) continue;
                    if (report[2] is 0x8F or 0xFF && report.Length >= 6 && report[3] == command && report[4] == tag)
                    {
                        Error = report[5];
                        return null;
                    }
                    if (report[2] == command && report[3] == tag) return report.Skip(4).Concat(new byte[16]).ToArray();
                }
                _hid.Sleep(0.005);
            }
            return null;
        }

        public void Dispose()
        {
            _long.Dispose();
            _short?.Dispose();
        }
    }
}

/// <summary>Logitech G PRO X 2 LIGHTSPEED on its receiver: the "Centurion" framing (report 51) on ffa0:0001.</summary>
internal static class LogitechCenturion
{
    private const byte SoftwareId = 1;

    public static IEnumerable<DeviceBattery> Poll(HidBus hid)
    {
        foreach (var info in hid.Enumerate(0x046D).Where(info => info.Pid == 0x0AF7 && info.Is(0xFFA0, 1)))
            if (Read(hid, info.Path) is { } reading)
                yield return Device("logitech-centurion:0af7", "Logitech G PRO X 2 LIGHTSPEED", reading.Level, reading.Charging, "headset");
    }

    private static (int Level, bool Charging)? Read(HidBus hid, string path)
    {
        try
        {
            using var device = hid.Open(path);

            IEnumerable<byte[]> Replies()
            {
                double end = hid.Now + 1.5;
                while (hid.Now < end)
                    if (device.Read(64, 100) is { Length: > 0 } reply) yield return reply;
            }

            byte[] Direct(byte feature, byte function, params byte[] parameters)
            {
                byte tag = (byte)(function | SoftwareId);
                Send([feature, tag, .. parameters]);
                foreach (var payload in Replies().Select(Payload).Where(payload => payload.Length >= 2))
                {
                    if (payload.Length >= 3 && payload.Begins(0xFF, feature, tag)) break;
                    if (payload.Begins(feature, tag)) return payload[2..];
                }
                throw new IOException("receiver");
            }

            byte[] Bridge(byte bridge, byte feature, byte function, params byte[] parameters)
            {
                byte tag = (byte)(function | SoftwareId);
                byte[] message = [0, feature, tag, .. parameters];
                Send([bridge, 0x10 | SoftwareId, 0, (byte)message.Length, .. message]);
                // The receiver acknowledges first, with our software id; the answer of the headset has 0 there.
                foreach (var payload in Replies().Select(Payload).Where(payload => payload.Length >= 7 && payload.Begins(bridge, 0x10) && payload[4] == 0))
                {
                    if (payload[5] == 0xFF && payload[6] == feature) break;
                    if (payload[5] == feature && payload[6] == tag) return payload[7..];
                }
                throw new IOException("headset");
            }

            void Send(byte[] payload) => device.Write(Frame(64, [0x51, (byte)(payload.Length + 1), 0, .. payload]));

            // Feature discovery: FeatureSet (0001) and the bridge (0003) on the receiver, then the same through the bridge.
            byte set = Direct(0, 0, 0, 1)[0];
            if (set == 0) return null;
            byte count = Direct(set, 0)[0];
            byte? bridge = null;
            for (byte n = 0; n < count && bridge is null; n++)
                if (Direct(set, 0x10, n) is { Length: >= 3 } feature && feature[1] == 0 && feature[2] == 3) bridge = n;
            if (bridge is not { } index) return null;
            set = Bridge(index, 0, 0, 0, 1)[0];
            if (set == 0) return null;
            count = Bridge(index, set, 0)[0];
            byte? battery = null;
            for (byte n = 0; n < count; n++)
                if (Bridge(index, set, 0x10, n) is { Length: >= 3 } feature && feature[1] == 1 && feature[2] == 4) battery = n;

            if (battery is { } soc)
                return Bridge(index, soc, 0) is { Length: > 0 } data && data[0] <= 100
                    ? (data[0], data.Length >= 3 && data[2] is 1 or 2 or 3) : null;

            // Firmware without the battery feature: a fixed request.
            device.Write(Frame(64, 0x51, 0x08, 0x00, 0x03, 0x1A, 0x00, 0x03, 0x00, 0x04, 0x0A));
            foreach (var reply in Replies().Where(reply => reply[0] == 0x51).Take(4))
            {
                if (reply.Length >= 7 && reply[1] == 0x05 && reply[6] == 0) return null;   // headset off
                if (reply.Length >= 13 && reply[1] == 0x0B && reply[8] == 0x04 && reply[10] <= 100) return (reply[10], reply[12] == 2);
            }
            return null;
        }
        catch (Exception error) when (error is IOException or IndexOutOfRangeException) { return null; }
    }

    private static byte[] Payload(byte[] report) =>
        report.Length >= 4 && report[0] == 0x51 && report[1] > 1 && report[1] + 2 <= report.Length ? report[3..(2 + report[1])] : [];
}

/// <summary>Astro A50 Gen 5 base station, on ff32:0074.</summary>
internal static class Astro
{
    public static IEnumerable<DeviceBattery> Poll(HidBus hid)
    {
        var infos = hid.Enumerate(0x046D).Where(info => info.Pid == 0x0B1C).ToList();
        if ((infos.Find(info => info.Is(0xFF32, 0x0074)) ?? infos.FirstOrDefault()) is not { } info) return [];
        try
        {
            using var device = hid.Open(info.Path);
            device.Write(Frame(64, 0x02, 0x0C, 3, 0, 0x06, 0x0C));
            for (int i = 0; i < 8; i++)
            {
                var reply = device.Read(64, 300);
                if (reply.Length <= 4 || reply[4] != 0x06) continue;
                // On the dock is how the station says that it charges.
                return reply.Length > 6 && reply.Begins(0x02, 0x0C) && reply[6] <= 100
                    ? [Device("astro:0b1c", "Astro A50 Gen 5", reply[6], reply.Length > 8 && reply[8] != 0, "headset")] : [];
            }
        }
        catch (IOException) { }
        return [];
    }
}
