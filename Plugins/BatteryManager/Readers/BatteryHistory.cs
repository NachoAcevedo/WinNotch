using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PersonalCards.BatteryManager;

/// <summary>How fast each device drains while it is in use, and how much use it has left. The file keeps the
/// format of Halo Battery's history.json.</summary>
internal sealed class BatteryHistory
{
    private const double MaxGap = 600, MinSpan = 1800, ForgetAfter = 60 * 86400.0;
    private const int MinDrop = 3, ResetRise = 3, MaxSamples = 400;
    private readonly string _path;
    private readonly Dictionary<string, Entry> _devices = new();

    private sealed class Entry
    {
        [JsonPropertyName("use")] public double Use { get; set; }
        [JsonPropertyName("last")] public double? Last { get; set; }
        [JsonPropertyName("seen")] public double? Seen { get; set; }
        /// <summary>Pairs of [seconds of use, level].</summary>
        [JsonPropertyName("samples")] public List<double[]> Samples { get; set; } = new();
        [JsonPropertyName("learned_rate"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? LearnedRate { get; set; }
    }

    public BatteryHistory(string path, double now)
    {
        _path = path;
        try
        {
            using var file = JsonDocument.Parse(File.ReadAllBytes(path));
            if (file.RootElement.ValueKind != JsonValueKind.Object ||
                !file.RootElement.TryGetProperty("devices", out var devices) || devices.ValueKind != JsonValueKind.Object) return;
            foreach (var device in devices.EnumerateObject())
            {
                Entry? entry;
                try { entry = device.Value.Deserialize<Entry>(); }
                catch (JsonException) { continue; }          // a damaged entry: start that device over
                if (entry?.Samples is null || entry.Samples.Any(sample => sample is not { Length: 2 })) continue;
                entry.Seen ??= now;
                if (entry.LearnedRate is not > 0) entry.LearnedRate = null;
                foreach (var sample in entry.Samples) sample[1] = Math.Truncate(sample[1]);
                Trim(entry);
                if (now - entry.Seen < ForgetAfter) _devices[device.Name] = entry;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
    }

    /// <summary>Keeps one reading. Coarse levels are too rough to measure a rate from.</summary>
    public void Record(DeviceBattery device, double now)
    {
        if (device.Approximate || device.Level is not int level) return;
        if (!_devices.TryGetValue(device.Key!, out var entry)) entry = _devices[device.Key!] = new Entry();
        entry.Seen = now;
        Rate(entry);                                         // keep the rate of this cycle before a charge resets it
        if (device.Charging)
        {
            Reset(entry);
            entry.Last = null;
            return;
        }
        if (!device.Online)
        {
            entry.Last = null;                               // asleep: the time until it wakes does not count
            return;
        }
        if (entry.Last is double last) entry.Use += Math.Min(Math.Max(now - last, 0), MaxGap);
        entry.Last = now;
        if (entry.Samples.Count > 0 && level >= entry.Samples[^1][1] + ResetRise) Reset(entry);
        if (entry.Samples.Count > 0 && level >= entry.Samples[^1][1]) return;   // a small rise is jitter
        entry.Samples.Add([entry.Use, level]);
        Trim(entry);
    }

    public long? SecondsLeft(DeviceBattery device) =>
        device is { Online: true, Charging: false, Approximate: false, Level: int level } &&
        _devices.TryGetValue(device.Key!, out var entry) && Rate(entry) is double rate
            ? (long)Math.Round(level / rate) : null;

    /// <summary>Devices missing from a complete scan stop counting use until they come back.</summary>
    public void Pause(Func<string, bool> missing)
    {
        foreach (var (key, entry) in _devices)
            if (missing(key)) entry.Last = null;
    }

    public void Save()
    {
        string temporary = _path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(new { devices = _devices }));
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void Trim(Entry entry) => entry.Samples.RemoveRange(0, Math.Max(0, entry.Samples.Count - MaxSamples));

    private static void Reset(Entry entry)
    {
        entry.Use = 0;
        entry.Samples.Clear();
    }

    private static double? Rate(Entry entry)
    {
        if (CurrentRate(entry) is double current) entry.LearnedRate = current;
        return entry.LearnedRate;
    }

    /// <summary>Least-squares fit of the level against the time of use since the last charge.</summary>
    private static double? CurrentRate(Entry entry)
    {
        if (entry.Samples.Count < 2) return null;
        var points = entry.Samples.ToList();
        double level = points[^1][1];
        if (entry.Use > points[^1][0]) points.Add([entry.Use, level]);
        if (points[^1][0] - points[0][0] < MinSpan || points[0][1] - level < MinDrop) return null;
        double meanTime = points.Sum(point => point[0]) / points.Count;
        double meanLevel = points.Sum(point => point[1]) / points.Count;
        double variance = points.Sum(point => (point[0] - meanTime) * (point[0] - meanTime));
        if (variance <= 0) return null;
        double slope = points.Sum(point => (point[0] - meanTime) * (point[1] - meanLevel)) / variance;
        return slope < 0 ? -slope : null;
    }
}
