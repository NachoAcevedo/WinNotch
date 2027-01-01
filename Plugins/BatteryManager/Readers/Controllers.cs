using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Windows.Gaming.Input;
using Windows.System.Power;
using static PersonalCards.BatteryManager.ReaderTools;

namespace PersonalCards.BatteryManager;

/// <summary>DualShock 4 and DualSense, over USB and Bluetooth.</summary>
internal static class PlayStation
{
    private const int UsbAdapter = 0x0BA0;

    private sealed record Connection(int Pid, string Name, string Serial, bool Bluetooth, (int Level, bool Charging)? Reading);

    public static IEnumerable<DeviceBattery> Poll(HidBus hid)
    {
        var connections = new List<Connection>();
        foreach (var group in hid.Enumerate(0x054C).Where(info => Name(info.Pid) != null)
            // Over USB there is no serial number: the device instance stands in for it.
            .GroupBy(info => (info.Pid, Serial: info.Serial.Length == 0 && !info.IsBluetooth ? "usb-" + info.Instance : info.Serial)))
        {
            (int, bool)? reading = null;
            double budget = hid.Now + 2.5;
            foreach (var info in group.OrderBy(info => info.Page == 1 && info.Usage is 4 or 5 ? 0 : 1))
            {
                double left = budget - hid.Now;
                if (left <= 0) break;
                (reading, bool basicMode) = Read(hid, info, Math.Min(1.5, left));
                if (reading is not null || basicMode) break;
            }
            connections.Add(new Connection(group.Key.Pid, Name(group.Key.Pid)!, group.Key.Serial, group.First().IsBluetooth, reading));
        }

        var devices = new List<Connection>();
        foreach (var group in connections.GroupBy(connection => connection.Pid))
        {
            var wireless = group.Where(connection => connection.Bluetooth).ToList();
            var wired = group.Where(connection => !connection.Bluetooth).ToList();
            if (wireless.Count != 1 || wired.Count == 0)
            {
                devices.AddRange(group);
                continue;
            }
            // The same controller on Bluetooth and on the cable: one icon, and the reading that charges wins.
            var (cable, radio) = (wired[0].Reading, wireless[0].Reading);
            devices.Add(wireless[0] with { Reading = cable is { Charging: true } ? cable : radio is { Charging: true } ? radio : cable ?? radio });
            devices.AddRange(wired.Skip(1));
        }

        foreach (var device in devices)
        {
            // The key only has the USB instance when there are two controllers of one model on USB.
            bool hasMac = device.Bluetooth && device.Serial.Length > 0;
            string id = hasMac || !device.Bluetooth && devices.Count(other => other.Pid == device.Pid && !(other.Bluetooth && other.Serial.Length > 0)) > 1
                ? device.Serial : "";
            yield return Device($"ps:{device.Pid:x4}:{id}", device.Name, device.Reading?.Level, device.Reading?.Charging == true,
                approximate: device.Reading is null);
        }
    }

    private static string? Name(int pid) => pid switch
    {
        0x05C4 or 0x09CC or 0x05C5 or UsbAdapter => "Sony DualShock 4",
        0x0CE6 => "Sony DualSense",
        0x0DF2 => "Sony DualSense Edge",
        _ => null
    };

    private static ((int, bool)? Reading, bool BasicMode) Read(HidBus hid, HidInfo info, double window)
    {
        using var device = hid.TryOpen(info.Path);
        if (device is null) return (null, false);
        bool dualSense = info.Pid is 0x0CE6 or 0x0DF2;
        var (report, at) = (info.IsBluetooth, dualSense) switch
        {
            (false, false) => (0x01, 30), (true, false) => (0x11, 32), (false, true) => (0x01, 53), (true, true) => (0x31, 54)
        };
        // Over Bluetooth this feature report switches the controller to its full report until it is turned off, which
        // hides it from DirectInput games: it is only sent in the full PlayStation mode. Over USB it is harmless.
        bool listenOnly = info.IsBluetooth && !hid.PlayStationFullMode;
        if (!listenOnly) device.TryGetFeature(dualSense ? (byte)0x05 : (byte)0x02, 64);
        double deadline = hid.Now + window;
        while (hid.Now < deadline)
        {
            byte[] data;
            try { data = device.Read(78); }
            catch (IOException) { break; }
            if (data.Length == 0)
            {
                hid.Sleep(0.005);
                continue;
            }
            if (data[0] != report || data.Length <= at)
            {
                if (listenOnly && data[0] == 0x01) return (null, true);          // the basic report has no battery
                continue;
            }
            // The wireless adapter also reports with no controller paired to it.
            if (info.Pid == UsbAdapter && data.Length > 31 && (data[31] & 0x04) != 0) return (null, false);
            int level = Math.Min(data[at] & 0x0F, 10) * 10;
            return ((level, dualSense ? data[at] >> 4 is 1 or 2 : (data[at] & 0x10) != 0), false);
        }
        return (null, false);
    }
}

/// <summary>Switch Pro Controller and Joy-Con over Bluetooth. On USB they charge and are not read.</summary>
internal static class Nintendo
{
    public static IEnumerable<DeviceBattery> Poll(HidBus hid)
    {
        byte counter = 0;
        foreach (var info in hid.Enumerate(0x057E).Where(info => info.IsBluetooth))
        {
            string? name = info.Pid switch
            {
                0x2006 => "Nintendo Joy-Con (L)", 0x2007 => "Nintendo Joy-Con (R)", 0x2009 => "Nintendo Switch Pro Controller", _ => null
            };
            // High nibble: level 0 to 8 in steps of 2, and bit 4 while it charges.
            if (name is null || Read(hid, info.Path, ref counter) is not { } battery || (battery & 0xE0) > 0x80) continue;
            yield return Device($"switch:{info.Pid:x4}:{info.Serial}", name, ((battery & 0xE0) >> 4) * 100 / 8, (battery & 0x10) != 0,
                "gamepad", approximate: true, via: "bluetooth");
        }
    }

    private static byte? Read(HidBus hid, string path, ref byte counter)
    {
        using var device = hid.TryOpen(path);
        if (device is null) return null;
        double start = hid.Now, sent = 0;
        int sends = 0;
        while (true)
        {
            // Listen first: if Steam has the controller in full mode nothing is written. Otherwise ask for the device
            // information (subcommand 02, with neutral rumble), and once more after 0.3 s.
            double now = hid.Now;
            if (sends == 0 && now - start >= 0.1 || sends == 1 && now - sent >= 0.3)
            {
                var request = Frame(49, 0x01, counter, 0x00, 0x01, 0x40, 0x40, 0x00, 0x01, 0x40, 0x40, 0x02);
                counter = (byte)((counter + 1) & 0x0F);
                if (device.Write(request) < 0) return null;
                if (sends++ == 0) sent = now;
            }
            if (sends > 0 && now - sent >= 0.6) return null;
            byte[] data;
            try { data = device.Read(64); }
            catch (IOException) { return null; }
            if (data.Length == 0) hid.Sleep(0.005);
            else if (data.Length >= 3 && data[0] is 0x21 or 0x30 or 0x31) return data[2];
        }
    }
}

/// <summary>8BitDo controllers in D-input mode. Only listens: switching them to the report that carries the battery
/// hides them from DirectInput games.</summary>
internal static class EightBitDo
{
    private static readonly Dictionary<int, string> Known = new()
    {
        [0x6000] = "8BitDo SF30 Pro", [0x6100] = "8BitDo SF30 Pro", [0x6001] = "8BitDo SN30 Pro", [0x6101] = "8BitDo SN30 Pro",
        [0x6003] = "8BitDo Pro 2", [0x6006] = "8BitDo Pro 2", [0x6009] = "8BitDo Pro 3"
    };

    public static IEnumerable<DeviceBattery> Poll(HidBus hid)
    {
        foreach (var group in hid.Enumerate(0x2DC8).Where(info => Known.ContainsKey(info.Pid)).GroupBy(info => (info.Pid, info.Serial, info.IsBluetooth)))
        {
            var (pid, serial, bluetooth) = group.Key;
            (int Level, bool Charging)? reading = null;
            double budget = hid.Now + 1;
            foreach (var info in group.OrderBy(info => info.Page == 1 && info.Usage is 4 or 5 ? 0 : 1))
            {
                double left = budget - hid.Now;
                if (left <= 0) break;
                reading = Read(hid, info.Path, pid == 0x6009 || !bluetooth ? 0x04 : 0x01, Math.Min(0.4, left));
                if (reading is not null) break;
            }
            yield return Device($"8bitdo:{pid:x4}:{serial}", Known[pid], reading?.Level, reading?.Charging == true, "gamepad",
                reading is null, via: bluetooth ? "bluetooth" : "");
        }
    }

    private static (int, bool)? Read(HidBus hid, string path, int report, double window)
    {
        using var device = hid.TryOpen(path);
        if (device is null) return null;
        double deadline = hid.Now + window;
        int count = 0;
        try
        {
            while (hid.Now < deadline && count < 16)
            {
                var data = device.Read(64);
                if (data.Length == 0)
                {
                    hid.Sleep(0.005);
                    continue;
                }
                count++;
                // A level of 0 is the padding of the ordinary report, not an empty battery.
                if (data[0] == report && data.Length > 14 && (data[14] & 0x7F) is > 0 and <= 100) return (data[14] & 0x7F, (data[14] & 0x80) != 0);
            }
        }
        catch (IOException) { }
        return null;
    }
}

/// <summary>Steam Controller (2025) through its puck: one slot per interface, 2 to 5. Only listens.</summary>
internal static class Steam
{
    public static IEnumerable<DeviceBattery> Poll(HidBus hid)
    {
        foreach (var slot in hid.Enumerate(0x28DE).Where(info => info.Pid is 0x1304 or 0x1305 && info.Interface is >= 2 and <= 5)
            .OrderBy(info => info.Interface).ThenBy(info => info.Page).ThenBy(info => info.Usage).GroupBy(info => info.Interface))
        {
            var info = slot.FirstOrDefault(info => info.Is(0xFF00, 1)) ?? slot.FirstOrDefault(info => info.Page >= 0xFF00) ??
                slot.FirstOrDefault(info => info.Is(1, 5));
            if (info is null) continue;
            var (active, battery) = Read(hid, info.Path);
            if (active)
                yield return Device($"steam:{info.Pid:x4}:{info.Interface}", "Steam Controller", battery?.Level, battery?.Charging == true,
                    "gamepad", battery is null);
        }
    }

    private static (bool Active, (int Level, bool Charging)? Battery) Read(HidBus hid, string path)
    {
        using var device = hid.TryOpen(path);
        if (device is null) return default;
        bool state = false, reported = false;
        int? wireless = null;                                // 1 = disconnected, 2 = connected
        (int, bool)? battery = null;
        double start = hid.Now;
        try
        {
            // An awake controller sends its battery every 2.5 s: then it is worth listening for longer.
            for (int count = 0; count < 4096 && wireless != 1 && hid.Now < start + (state || wireless == 2 ? 5 : 0.4);)
            {
                var data = device.Read(64);
                if (data.Length == 0)
                {
                    hid.Sleep(0.005);
                    continue;
                }
                count++;
                if (data[0] is 0x42 or 0x45 or 0x47) state = true;
                else if (data[0] is 0x79 or 0x46 && data.Length >= 2) wireless = data[1];
                else if (data[0] == 0x43)
                {
                    reported = true;
                    if (data.Length >= 15 && data[1] is 1 or 2 or 4 && data[2] <= 100) battery = (data[2], data[1] != 1);
                }
            }
        }
        catch (IOException) { }
        return (wireless != 1 && (state || wireless == 2 || reported), battery);
    }
}

/// <summary>Controllers that speak the Xbox protocol: the percentage of Windows.Gaming.Input when there is one, and the
/// four levels of XInput otherwise.</summary>
internal static partial class XInput
{
    private const int Microsoft = 0x045E, GameSir = 0x3537;

    // Product ids that Microsoft only uses over Bluetooth (SDL, usb_ids.h).
    private static readonly int[] BluetoothPids = { 0x02E0, 0x02FD, 0x0B05, 0x0B0C, 0x0B13, 0x0B20, 0x0B21, 0x0B22 };

    internal sealed record Report(int Vid, int Pid, string Name, BatteryStatus? Status, int? Level);

    public static IEnumerable<DeviceBattery> Poll(HidBus hid)
    {
        var slots = new List<(int Slot, byte Type, byte Level)>();
        for (int slot = 0; slot < 4; slot++)
            if (XInputGetState(slot, out _) == 0)
                slots.Add(XInputGetBatteryInformation(slot, 0, out var battery) == 0 ? (slot, battery.Type, battery.Level) : (slot, (byte)0, (byte)0));
        return slots.Count == 0 ? [] : Combine(slots, Reports(hid),
            hid.Enumerate(GameSir).Concat(hid.Enumerate(Microsoft)).ToList(), HidNative.InterfacePaths());
    }

    internal static List<DeviceBattery> Combine(List<(int Slot, byte Type, byte Level)> slots, List<Report> all, List<HidInfo> infos, string[] paths)
    {
        // The list of Windows is not the list of slots: both are paired in order only when the counts agree.
        var statuses = all.Count == slots.Count ? all : [];
        var reports = all.Where(report => report.Vid is GameSir or Microsoft).ToList();
        if (reports.Count != slots.Count) reports = [];

        int vendor = infos.Any(info => info.Vid == GameSir) ? GameSir
            : infos.Any(info => info.Vid == Microsoft && info.Product.Contains("controller", StringComparison.OrdinalIgnoreCase)) ? Microsoft : 0;
        string defaultName = vendor switch { GameSir => "GameSir controller", Microsoft => "Xbox controller", _ => "Gamepad" };
        var wireless = new HashSet<(int Vid, int Pid)>();
        var otherVendors = new HashSet<int>();
        foreach (string path in paths)
        {
            if (BluetoothPath().Match(path) is { Success: true } match)
                wireless.Add((Convert.ToInt32(match.Groups[1].Value[^4..], 16), Convert.ToInt32(match.Groups[2].Value, 16)));
            else if (VendorId().Match(path) is { Success: true } other)
                otherVendors.Add(Convert.ToInt32(other.Groups[1].Value, 16));
        }
        // All the interfaces of the vendor are on Bluetooth, or one of its controllers is.
        bool vendorOnBluetooth = vendor != 0 && (wireless.Any(id => id.Vid == vendor) && !otherVendors.Contains(vendor) ||
            infos.Any(info => info.Vid == vendor && BluetoothPath().IsMatch(info.Path) && (info.Page == 1 && info.Usage is 4 or 5 || info.Page >= 0xFF00)));

        var found = new List<DeviceBattery>();
        for (int i = 0; i < slots.Count; i++)
        {
            var (slot, type, coarse) = slots[i];
            var report = i < reports.Count && reports[i].Level is not null ? reports[i] : null;
            bool onBluetooth = report is null ? vendorOnBluetooth
                : wireless.Contains((report.Vid, report.Pid)) || report.Vid == Microsoft && BluetoothPids.Contains(report.Pid);
            // Type: 01 wired, 02 alkaline, 03 NiMH. "Low" is 20 % so that it reaches the alert threshold.
            bool wired = type == 1;
            int? level = wired ? 100 : type is 0 or 0xFF ? null : coarse switch { 0 => 5, 1 => 20, 2 => 55, 3 => 100, _ => null };
            bool charging = wired, approximate = true;
            if (report is not null && !onBluetooth)
                (level, charging, approximate) = (report.Level, report.Status == BatteryStatus.Charging, false);
            // Over Bluetooth the percentage of Windows is wrong, and a receiver can say "wired" for a battery that discharges.
            else if (wired && (report is not null || i < statuses.Count && statuses[i].Status == BatteryStatus.Discharging))
                (level, charging) = (null, false);
            string name = report is { Name.Length: > 0 } ? report.Name : defaultName;
            found.Add(Device($"xinput:{slot}", slots.Count > 1 ? $"{name} {i + 1}" : name, level, charging, "gamepad", approximate,
                via: onBluetooth ? "bluetooth" : ""));
        }
        return found;
    }

    /// <summary>The XInput controllers that Windows.Gaming.Input knows. Its list fills a little after the first use.</summary>
    private static List<Report> Reports(HidBus hid)
    {
        var reports = new List<Report>();
        try
        {
            for (int i = 0; i < 30 && RawGameController.RawGameControllers.Count == 0; i++) hid.Sleep(0.1);
            hid.Sleep(0.3);
            foreach (var controller in RawGameController.RawGameControllers)
            {
                // The list also has wheels, flight sticks and other devices that XInput does not see.
                if (Gamepad.FromGameController(controller) is null) continue;
                var battery = controller.TryGetBatteryReport();
                reports.Add(Describe(controller.HardwareVendorId, controller.HardwareProductId, controller.DisplayName, battery?.Status,
                    battery?.RemainingCapacityInMilliwattHours, battery?.FullChargeCapacityInMilliwattHours));
            }
        }
        catch (Exception error) when (error is not OperationCanceledException) { return []; }
        return reports;
    }

    internal static Report Describe(int vid, int pid, string name, BatteryStatus? status, int? remaining, int? full)
    {
        name = name.Trim();
        string vendorName = vid switch { GameSir => "GameSir controller", Microsoft => "Xbox controller", _ => "" };
        if (name.Contains("hid", StringComparison.OrdinalIgnoreCase)) name = vendorName;    // "HID-compliant game controller"
        else if (vendorName.Length > 0 && name.ToLowerInvariant() is "" or "xbox controller" or "xbox one controller" or
            "controller (xbox one for windows)" or "xbox wireless controller") name = vendorName;
        return new Report(vid, pid, name, status, full > 0 && remaining is not null
            ? Math.Clamp((int)Math.Round(remaining.Value * 100.0 / full.Value), 0, 100) : null);
    }

    [GeneratedRegex(@"\{0000(?:1124|1812)-0000-1000-8000-00805f9b34fb\}[^#]*?vid&([0-9a-f]+)_pid&([0-9a-f]{4})", RegexOptions.IgnoreCase)]
    private static partial Regex BluetoothPath();
    [GeneratedRegex("vid[_&]([0-9a-f]{4})", RegexOptions.IgnoreCase)]
    private static partial Regex VendorId();

    [StructLayout(LayoutKind.Sequential)] private struct Battery { public byte Type, Level; }
    [StructLayout(LayoutKind.Sequential)] private struct State { public uint Packet; public ushort Buttons; public byte Left, Right; public short X, Y, X2, Y2; }
    [DllImport("xinput1_4.dll")] private static extern int XInputGetState(int slot, out State state);
    [DllImport("xinput1_4.dll")] private static extern int XInputGetBatteryInformation(int slot, byte device, out Battery battery);
}
