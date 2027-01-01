using System.Text.RegularExpressions;
using Windows.Devices.Bluetooth;
using static PersonalCards.BatteryManager.ReaderTools;

namespace PersonalCards.BatteryManager;

/// <summary>Bluetooth devices whose level Windows itself knows, as in Settings. Windows splits each device into several
/// nodes, which are matched by the address in their instance ids.</summary>
internal static partial class Bluetooth
{
    private static readonly DeviceNode.Key Battery = new("104ea319-6ee2-4701-bd47-8ddbf425bbe5", 2);
    private static readonly DeviceNode.Key Connected = new("83da6326-97a6-4088-9453-a1923f573b29", 15);
    private static readonly string[] AudioServices = { "0000110b-", "0000111e-", "00001108-", "00001131-" };

    private sealed class Entry
    {
        public int? Level;
        public bool? NodeConnected;
        public string? RootName, NodeName;
        public bool Classic, LowEnergy, NodeOk, Audio;
    }

    public static IEnumerable<DeviceBattery> Poll(HidBus hid)
    {
        var entries = new Dictionary<string, Entry>();
        foreach (string id in new[] { "BTHENUM", "BTHLE", "BTHLEDEVICE" }.SelectMany(DeviceNode.Present).Select(id => id.ToUpperInvariant()))
        {
            if (Address(id) is not { } address) continue;
            if (!entries.TryGetValue(address, out var entry)) entry = entries[address] = new Entry();
            uint node = DeviceNode.FromId(id);
            string? name = DeviceNode.Text(node, DeviceNode.Name);
            if (RootNode().Match(id) is { Success: true } root)
            {
                if (root.Groups[1].Value == "BTHLE") entry.LowEnergy = true;
                else entry.Classic = true;
                if (!string.IsNullOrEmpty(name)) entry.RootName = name;
            }
            if (AudioServices.Any(service => id.Contains(service, StringComparison.OrdinalIgnoreCase))) entry.Audio = true;
            if (DeviceNode.Value(node, Battery) is { Length: > 0 } level)
            {
                entry.Level = level[0];
                entry.NodeName ??= name;
                entry.NodeOk |= DeviceNode.IsOk(node);
            }
            if (DeviceNode.Value(node, Connected) is { Length: > 0 } connected)
                entry.NodeConnected = entry.NodeConnected == true || connected[0] != 0;
        }

        foreach (var (address, entry) in entries.Where(entry => entry.Value.Level is not null))
        {
            bool? connected = null;
            bool failed = false;
            string kind = "";
            ulong number = Convert.ToUInt64(address, 16);
            if (entry.Classic) Ask(() => QueryClassic(number, hid.Token));
            if (entry.LowEnergy) Ask(() => QueryLowEnergy(number, hid.Token));
            // Windows' own connection state first; the flag of the node flickers, so it is only the fallback.
            if (connected ?? entry.NodeConnected ?? (!failed && entry.NodeOk))
                yield return Device("bt:" + address, (entry.RootName ?? entry.NodeName ?? "Bluetooth " + address).Trim(), entry.Level, false,
                    kind.Length > 0 ? kind : entry.Audio ? "headset" : "");

            void Ask(Func<(bool Connected, string Kind)?> query)
            {
                try
                {
                    if (query() is not { } answer) return;
                    connected = connected == true || answer.Connected;
                    if (kind.Length == 0) kind = answer.Kind;
                }
                catch (Exception error) when (error is not OperationCanceledException) { failed = true; }
            }
        }
    }

    private static (bool, string)? QueryClassic(ulong address, CancellationToken token)
    {
        using var device = BluetoothDevice.FromBluetoothAddressAsync(address).AsTask(token).WaitAsync(TimeSpan.FromSeconds(3), token).GetAwaiter().GetResult();
        return device is null ? null : (device.ConnectionStatus == BluetoothConnectionStatus.Connected, KindFromClass(device.ClassOfDevice.RawValue));
    }

    private static (bool, string)? QueryLowEnergy(ulong address, CancellationToken token)
    {
        using var device = BluetoothLEDevice.FromBluetoothAddressAsync(address).AsTask(token).WaitAsync(TimeSpan.FromSeconds(3), token).GetAwaiter().GetResult();
        return device is null ? null : (device.ConnectionStatus == BluetoothConnectionStatus.Connected, KindFromAppearance(device.Appearance.RawValue));
    }

    internal static string KindFromClass(uint raw)
    {
        uint major = raw >> 8 & 0x1F, minor = raw >> 2 & 0x3F;
        if (major == 4) return minor is 1 or 2 or 6 ? "headset" : "";            // headset, hands-free, headphones
        if (major != 5) return "";
        if ((minor & 0x0F) is 1 or 2) return "gamepad";
        return (minor >> 4) switch { 1 or 3 => "keyboard", 2 => "mouse", _ => "" };
    }

    internal static string KindFromAppearance(ushort raw) => (raw >> 6, raw & 0x3F) switch
    {
        (0x0F, 1) => "keyboard", (0x0F, 2) => "mouse", (0x0F, 3 or 4) => "gamepad", (0x25, _) => "headset", _ => ""
    };

    /// <summary>Address in the instance id of any node of a device.</summary>
    internal static string? Address(string id)
    {
        if (DeviceAddress().Match(id) is { Success: true } match) return match.Groups[1].Value;
        return AnyAddress().Matches(id) is { Count: > 0 } all ? all[^1].Value : null;
    }

    [GeneratedRegex(@"DEV_([0-9A-F]{12})(?![0-9A-F])")] private static partial Regex DeviceAddress();
    [GeneratedRegex(@"(?<![0-9A-F])[0-9A-F]{12}(?![0-9A-F])")] private static partial Regex AnyAddress();
    [GeneratedRegex(@"^(BTHENUM|BTHLE)\\DEV_[0-9A-F]{12}")] private static partial Regex RootNode();
}
