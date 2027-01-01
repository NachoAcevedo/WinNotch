# BatteryManager

BatteryManager adds the **Baterías** card to WinNotch. It reads supported Bluetooth and receiver-connected devices with a C# port of Halo Battery's hardware providers: it talks to HID, XInput and Windows directly, with no separate program. It refreshes in the background every two minutes while BatteryManager is enabled. After the first reading, the notch briefly shows an alert when a device drops to 30% or 15%, using the critical alert if it crosses both thresholds in one reading.

## Build

On Windows x64, use the .NET 8 SDK. From the repository root:

```powershell
dotnet build Plugins/BatteryManager/BatteryManager.csproj -c Release
```

Put `BatteryManager.dll` from the Release build in `%AppData%\WinNotch\Plugins\personal.card.batterymanager`. Restart WinNotch and open **Baterías**. Versions before 1.0.17 also used `%AppData%\WinNotch\BatteryManager\Reader`, which can be deleted; keep `history.json`.

The providers in `Readers` are ported from [Halo Battery at 2251f05](https://github.com/HeyOkay/HaloBattery/tree/2251f0534a8e886c9692ead42056059b4f69d8c0/providers) and retain its [MIT license](LICENSE.HaloBattery).
