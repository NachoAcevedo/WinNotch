using System;
using System.Collections.Generic;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;

namespace WinNotch.Services;

/// <summary>
/// Announces Bluetooth devices the moment they connect (Classic and LE), with the
/// battery level Windows reports for them when it has one.
/// </summary>
public sealed class BluetoothService : IDisposable
{
    // DEVPKEY_Bluetooth_Battery: percent, only for devices that publish it.
    private const string BatteryProperty = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2";
    // Classic and LE often announce the same device back to back: one notice per name.
    private static readonly TimeSpan DuplicateWindow = TimeSpan.FromSeconds(8);

    private readonly List<DeviceWatcher> _watchers = new();
    private readonly Dictionary<string, DateTime> _recent = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();

    /// <summary>Raised on a background thread: device name and battery percent, if known.</summary>
    public event Action<string, int?>? DeviceConnected;

    public void Start()
    {
        if (_watchers.Count > 0) return;
        try
        {
            Watch(BluetoothDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected));
            Watch(BluetoothLEDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected));
        }
        catch (Exception ex)
        {
            // No Bluetooth radio / stack: nothing to announce.
            System.Diagnostics.Debug.WriteLine($"Bluetooth watcher unavailable: {ex.Message}");
        }
    }

    private void Watch(string selector)
    {
        var watcher = DeviceInformation.CreateWatcher(selector, new[] { BatteryProperty });
        bool ready = false;
        // Devices already connected at startup arrive before EnumerationCompleted: those are skipped.
        watcher.Added += (_, info) => { if (ready) Announce(info); };
        watcher.Updated += (_, _) => { };
        watcher.Removed += (_, _) => { };
        watcher.EnumerationCompleted += (_, _) => ready = true;
        _watchers.Add(watcher);
        watcher.Start();
    }

    private void Announce(DeviceInformation info)
    {
        string name = string.IsNullOrWhiteSpace(info.Name) ? "Dispositivo Bluetooth" : info.Name;
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            if (_recent.TryGetValue(name, out var last) && now - last < DuplicateWindow) return;
            _recent[name] = now;
        }

        int? battery = info.Properties.TryGetValue(BatteryProperty, out var value) && value is IConvertible number
            && Convert.ToInt32(number) is >= 0 and <= 100 and var level ? level : null;
        DeviceConnected?.Invoke(name, battery);
    }

    public void Dispose()
    {
        foreach (var watcher in _watchers)
        {
            try
            {
                if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                    watcher.Stop();
            }
            catch (Exception) { }
        }
        _watchers.Clear();
    }
}
